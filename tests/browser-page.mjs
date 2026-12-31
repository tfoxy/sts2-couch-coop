// What the browser tests of the host's pages share: a name for the host that is not loopback, and a check of
// what a page has drawn.
import { once } from "node:events";
import { createServer, request } from "node:http";
import { connect } from "node:net";

// Loopback itself is a secure context even over HTTP. Map just game.local in the test browser,
// preserving Host, Origin and the protocol all the way to the C# listener. `tunnels` names other hosts the
// browser may reach, as "name:443" to a local port.
export async function localProxy(port, tunnels = {}) {
  const host = "game.local:" + port;
  const proxy = createServer((req, res) => {
    if (req.headers.host !== host) return res.writeHead(403).end();
    const { pathname, search } = new URL(req.url, "http://" + host);
    const upstream = request({ hostname: "127.0.0.1", port, method: req.method,
      path: pathname + search, headers: req.headers }, response => {
      res.writeHead(response.statusCode, response.headers);
      response.pipe(res);
    });
    upstream.on("error", () => res.destroy());
    req.pipe(upstream);
  });
  function bridge(socket, head, to = port) {
    const upstream = connect(to, "127.0.0.1");
    upstream.write(head);
    socket.on("error", () => upstream.destroy()).on("close", () => upstream.destroy());
    upstream.on("error", () => socket.destroy()).on("close", () => socket.destroy());
    socket.pipe(upstream).pipe(socket);
  }
  proxy.on("connect", (req, socket, head) => {
    if (req.url !== host && !Object.hasOwn(tunnels, req.url)) return socket.destroy();
    socket.write("HTTP/1.1 200 Connection Established\r\n\r\n");
    bridge(socket, head, tunnels[req.url]);
  });
  proxy.on("upgrade", (req, socket, head) => {
    if (req.headers.host !== host) return socket.destroy();
    const { pathname, search } = new URL(req.url, "http://" + host);
    const headers = Object.entries(req.headers).map(([k, v]) => k + ": " + v).join("\r\n");
    bridge(socket, Buffer.concat([Buffer.from(`GET ${pathname}${search} HTTP/1.1\r\n${headers}\r\n\r\n`), head]));
  });
  proxy.listen(0, "127.0.0.1");
  await once(proxy, "listening");
  return proxy;
}

// Sample the composited page so an empty stage or a hidden canvas cannot pass.
// The fixture's magenta rectangle covers about 7% of the 1920x1080 picture.
export async function hasMirrorMarker(mirror, path) {
  const image = await mirror.screenshot({ path });
  return mirror.evaluate(async png => {
    const bytes = Uint8Array.from(atob(png), c => c.charCodeAt(0));
    const bitmap = await createImageBitmap(new Blob([bytes], { type: "image/png" }));
    const canvas = document.createElement("canvas");
    canvas.width = 160;
    canvas.height = 90;
    const ctx = canvas.getContext("2d");
    ctx.drawImage(bitmap, 0, 0, canvas.width, canvas.height);
    bitmap.close();
    const { data } = ctx.getImageData(0, 0, canvas.width, canvas.height);
    let magenta = 0;
    for (let i = 0; i < data.length; i += 4)
      if (data[i] > 220 && data[i + 1] < 35 && data[i + 2] > 220) magenta++;
    return magenta > canvas.width * canvas.height * 0.01;
  }, image.toString("base64"));
}
