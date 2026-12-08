const target = process.argv[2];
if (!target) throw new Error("usage: iphone-harness-preflight.mjs URL");
const url = new URL(target);
if (url.protocol !== "http:" && url.protocol !== "https:") throw new Error("harness URL must be HTTP(S)");

// The first shell request warms the server's visit/device diagnostics. On a cold hosted macOS process that work
// can take materially longer than later requests, especially while CoreSimulator services are starting. Keep the
// probe bounded, but let this deliberate warm-up reach the server's own 30-second network-write deadline.
const response = await fetch(url, { redirect: "error", signal: AbortSignal.timeout(30_000) });
if (!response.ok) throw new Error(`HTTP preflight failed: ${response.status}`);

const socketUrl = new URL("/ws", url);
socketUrl.protocol = url.protocol === "https:" ? "wss:" : "ws:";
socketUrl.searchParams.set("watch", "0");
socketUrl.searchParams.set("staticBg", "0");
socketUrl.searchParams.set("cardFlight", "1");
socketUrl.searchParams.set("handTween", "1");
socketUrl.searchParams.set("trailDrive", "0");
// The server writes the handshake, then builds and sends the viewer's first session (in the burst profiles that
// readies every mirror seat) before it reads the client's close frame, so the close event waits on that cold session
// setup too. Give this stage the same bounded warm-up as the HTTP request, and say which half of it stalled.
const SocketWarmupMs = 30_000;
await new Promise((resolve, reject) => {
  const socket = new WebSocket(socketUrl);
  let opened = false;
  const timer = setTimeout(() => {
    // Reject first: closing a socket that is still connecting fires `error` synchronously, which would otherwise
    // settle the promise with the generic failure instead of this timeout.
    reject(new Error(opened
      ? `WebSocket preflight timed out after ${SocketWarmupMs} ms waiting for the server to finish the session and close`
      : `WebSocket preflight timed out after ${SocketWarmupMs} ms waiting for the handshake`));
    socket.close();
  }, SocketWarmupMs);
  socket.addEventListener("open", () => {
    opened = true;
    socket.close(1000, "preflight");
  });
  socket.addEventListener("close", () => {
    clearTimeout(timer);
    resolve();
  });
  socket.addEventListener("error", () => {
    clearTimeout(timer);
    reject(new Error(opened ? "WebSocket preflight failed after the handshake" : "WebSocket preflight failed before the handshake"));
  });
});

process.stdout.write("iphone-harness-preflight: ok\n");
