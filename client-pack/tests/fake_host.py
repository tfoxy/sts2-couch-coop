"""Dependency-free loopback WebSocket host for the pack's control contract."""
import argparse
import asyncio
import base64
from contextlib import suppress
import hashlib
import json
import os
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import unittest
from urllib.parse import parse_qs, urlsplit

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("editor")
parser.add_argument("project")
parser.add_argument("output", type=Path)
parser.add_argument("--shell", nargs=3, metavar=("PROJECT", "SERVE_PACK", "FINGERPRINT"))
ARGS = parser.parse_args()
OUTPUT = ARGS.output
TOKEN = "abcdef0123456789" * 4
# The real host emits Convert.ToHexString (upper case); the pack must accept it.
SEAT = "0123456789ABCDEF" * 2
SELECTORS = dict(staticBg=["0"], cardFlight=["1"], handTween=["1"], trailDrive=["0"])
SEAT_SCHEMA = json.loads((Path(__file__).resolve().parents[2] / "frontend/src/mirror/seatSettings.json").read_text())
SEAT_SETTINGS = [item for item in SEAT_SCHEMA["settings"] if "native" in item["platforms"]]
SEAT_DEFAULTS = {item["key"]: item["default"] for item in SEAT_SETTINGS}


async def send(writer, message):
    data = json.dumps(message).encode()
    header = bytes([0x81, len(data)]) if len(data) < 126 else b"\x81\x7e" + struct.pack("!H", len(data))
    writer.write(header + data)
    await writer.drain()


async def receive(reader):
    first, second = await reader.readexactly(2)
    if first & 15 == 8:
        raise EOFError("WebSocket closed")
    assert first == 0x81 and second & 128, "expected masked JSON text frame"
    size = second & 127
    if size == 126:
        size = struct.unpack("!H", await reader.readexactly(2))[0]
    elif size == 127:
        size = struct.unpack("!Q", await reader.readexactly(8))[0]
    mask = await reader.readexactly(4)
    data = await reader.readexactly(size)
    text = bytes(byte ^ mask[i % 4] for i, byte in enumerate(data)).decode()
    return json.loads(text), text


def session(epoch, ready=True, access=True, stream_protocol=None):
    message = dict(type="session", hostAccess=dict(allowed=access, reason="allowed" if access else "menu-open"),
                   rendererState=dict(state="armed", presentationEpoch=epoch, presentationReady=ready,
                                      presentationWidth=1920, presentationHeight=1080))
    if stream_protocol is not None:
        message["renderStream"] = dict(url="/render-stream", resourceBase="/resources", token=TOKEN,
                                       protocol=stream_protocol, presentation=[1920, 1080], inputEcho=True)
    return message


async def run_godot(project, args, env, log_path, stop=None):
    with log_path.open("wb") as log:
        process = await asyncio.create_subprocess_exec(
            ARGS.editor, "--headless", "--path", project, *args, env=env,
            stdout=log, stderr=asyncio.subprocess.STDOUT)
        exited = asyncio.create_task(process.wait())
        stopped = asyncio.create_task(stop.wait()) if stop is not None else None
        waiters = [exited, stopped] if stopped is not None else [exited]
        try:
            done, _ = await asyncio.wait(waiters, timeout=20, return_when=asyncio.FIRST_COMPLETED)
            if not done:
                raise TimeoutError(log_path.read_text())
            return process.returncode
        finally:
            if stopped is not None:
                stopped.cancel()
            if process.returncode is None:
                with suppress(ProcessLookupError):
                    process.kill()
            await asyncio.gather(*waiters, return_exceptions=True)


class ControlContract(unittest.TestCase):
    def run_scenario(self, scenario, env_overrides=None, args=(), log_name=None, settings=None):
        if settings is not None:
            args = [*args, "--seat-settings=" + json.dumps(settings)]
        return asyncio.run(self.scenario(scenario, env_overrides or {}, args, f"offline-{log_name or scenario}", settings))

    async def scenario(self, scenario, env_overrides, args, log_name, settings=None):
        messages, raw_inputs, writers, tasks = [], [], [], []
        errors = []
        control_writer = None
        presented = asyncio.Event()
        shell_done = asyncio.Event()
        expected_settings = {**SEAT_DEFAULTS, **(settings or {})}

        async def grant_access(reader, writer, epoch, ready=True):
            # The client has seen denied access. No message may be sent before the grant.
            with self.assertRaises(asyncio.TimeoutError, msg="Settings sent before access was allowed"):
                await asyncio.wait_for(reader.readexactly(1), 0.2)
            await send(writer, session(epoch, ready=ready))
            message, _ = await receive(reader)
            self.assertEqual(message, dict(type="settings", requestId="settings:1",
                                           refreshRate=int(expected_settings["refresh_rate"])))
            self.assertIs(type(message["refreshRate"]), int)
            messages.append(message)

        async def handle(reader, writer):
            nonlocal control_writer
            writers.append(writer)
            try:
                request = (await reader.readuntil(b"\r\n\r\n")).decode()
                lines = request.split("\r\n")
                route = urlsplit(lines[0].split()[1])
                self.assertEqual(route.path, "/ws")
                query = parse_qs(route.query)
                for key, value in SELECTORS.items():
                    self.assertEqual(query.pop(key), value)
                seat = query.pop("seat", None)
                # The real host requires every selector even on coordination-only sockets.
                self.assertEqual(query.pop("watch"), ["1"] if seat else ["0"])
                if seat:
                    self.assertEqual(seat, [SEAT])
                    self.assertRegex(query.pop("rendererPage")[0], r"^[0-9a-f]{32}$")
                self.assertEqual(query, {})
                headers = dict(line.split(": ", 1) for line in lines[1:] if ": " in line)
                self.assertFalse(any(key.lower() == "origin" for key in headers))
                key = next(value for key, value in headers.items() if key.lower() == "sec-websocket-key")
                accept = base64.b64encode(hashlib.sha1((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode()).digest())
                writer.write(b"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + b"\r\n\r\n")
                await writer.drain()
                # A non-watching control socket receives sessions, never scene-deltas.
                await send(writer, dict(type="session"))
                message, _ = await receive(reader)
                messages.append(message)
                if not seat:
                    control_writer = writer
                    self.assertEqual(message, dict(type="join", rendererProtocol=2, requestId="join:1", name="Offline player"))
                    if scenario == "rejection":
                        await send(writer, dict(type="session", requestId="join:1", joinRejection="no-free-instance", joinRejectionDetail=TOKEN))
                        return
                    route = "/ws?seat=" + SEAT if scenario != "invalid-route" else "ws://untrusted.test/ws?seat=" + SEAT
                    await send(writer, dict(type="session", requestId="join:1", connectionAttemptId="attempt-1", headlessMirrorPath=route))
                    if scenario == "invalid-route":
                        return
                    if scenario in ("shell", "unsupported-protocol", "seat-closed"):
                        await reader.read()
                        return
                    message, _ = await receive(reader)
                    messages.append(message)
                    self.assertEqual(message, dict(type="client-frame-presented", attemptId="attempt-1"))
                    presented.set()
                    # Keep reading: a duplicate receipt or input on the control socket is a failure.
                    try:
                        extra, _ = await receive(reader)
                        self.fail("Unexpected control message: " + str(extra.get("type")))
                    except (EOFError, asyncio.IncompleteReadError):
                        return
                else:
                    self.assertIsNotNone(control_writer)
                    self.assertFalse(control_writer.is_closing())
                    expected_renderer = dict(type="renderer", rendererProtocol=2, renderer="stream")
                    if expected_settings["stretch"]:
                        expected_aspect = 1.6
                        if scenario == "shell":
                            # The headless shell uses a synthetic window size.
                            expected_aspect = message["aspect"]
                            self.assertGreater(expected_aspect, 0)
                        expected_renderer["aspect"] = expected_aspect
                    self.assertEqual(message, expected_renderer)
                    if scenario == "seat-closed":
                        writer.close()
                        return
                    if scenario == "shell":
                        await send(writer, session(41, ready=False, access=False))
                        await grant_access(reader, writer, 42, ready=False)
                        shell_done.set()
                        await reader.read()
                        return
                    if scenario == "unsupported-protocol":
                        await send(writer, session(41, ready=False, access=False, stream_protocol=23))
                        await reader.read()
                        return
                    self.assertFalse(presented.is_set(), "receipt before the simulated first frame")
                    await send(writer, session(41, ready=False, access=False, stream_protocol=24))
                    await presented.wait()
                    # The first synthetic tap was unready and must not have sent any input.
                    await grant_access(reader, writer, 42)
                    for epoch in [42, 43]:
                        for pressed in [True, False]:
                            message, raw = await receive(reader)
                            sequence = len(raw_inputs) + 1
                            expected = dict(type="input", requestId=f"input:{sequence}", kind="click",
                                            button="left", pressed=pressed, coordX=812, coordY=640,
                                            presentationEpoch=epoch)
                            if "--input-echo" in args and epoch == 42 and not pressed:
                                expected["inputEcho"] = dict(stream_id="0123456789abcdef" * 2, run=3, seq=7)
                            self.assertEqual(message, expected)
                            messages.append(message)
                            raw_inputs.append(raw)
                        if epoch == 42:
                            await send(writer, dict(type="input-result", requestId="input:2", success=True))
                            # Stale and access-denied sessions must not create input.
                            await send(writer, session(41))
                            await send(writer, session(43, access=False))
                            await send(writer, session(43))
                    await send(writer, dict(type="input-result", requestId="input:4", success=False,
                                           code="access-denied", message=TOKEN))
                    try:
                        await receive(reader)
                        self.fail("Unexpected extra seat message")
                    except (EOFError, asyncio.IncompleteReadError):
                        pass
            except Exception as error:
                errors.append(error)
                shell_done.set()

        async def connected(reader, writer):
            task = asyncio.create_task(handle(reader, writer))
            tasks.append(task)

        server = await asyncio.start_server(connected, "127.0.0.1", 0)
        port = server.sockets[0].getsockname()[1]
        env = {key: value for key, value in os.environ.items()
               if key not in ["DISPLAY", "WAYLAND_DISPLAY", "COUCH_PACK_DIAGNOSTICS"]
               and not key.startswith("RS_RECEIVER_")}
        env.update(env_overrides)
        project, godot_args, stop = ARGS.project, ["--script", "res://tests/offline.gd"], None
        if scenario == "shell":
            project, godot_args, stop = ARGS.shell[0], [], shell_done
        log_path = OUTPUT / f"{log_name}.log"
        try:
            with tempfile.TemporaryDirectory(dir=OUTPUT) as directory:
                env["XDG_DATA_HOME"] = directory
                status = await run_godot(
                    project, [*godot_args, "--", f"--host-origin=http://127.0.0.1:{port}",
                              "--player-name= Offline player ", *args], env, log_path, stop)
            text = log_path.read_text()
            self.assertNotIn(TOKEN, text, "credential leaked in Godot logs")
            if errors:
                raise errors[0]
            self.assertNotIn("SCRIPT ERROR", text, text)
            self.assertNotIn("Parse Error:", text, text)
            self.assertNotIn("ERROR:", text, text)
            self.assertIn("[pack] Couch seat initialized", text)
            if scenario != "shell":
                self.assertEqual(status, 0, text)
            if scenario == "shell":
                self.assertIn("[shell] sha256 verified:", text)
                self.assertIn("[shell] load_resource_pack succeeded:", text)
                self.assertIn("[shell] verified pack version=", text)
                self.assertEqual([m["type"] for m in messages], ["join", "renderer", "settings"], text)
                (OUTPUT / "shell-host.json").write_text(json.dumps(messages, indent=2) + "\n")
            elif scenario == "flow":
                self.assertIn("[offline] input-result: ok", text)
                self.assertIn("[offline] input-result: access-denied", text)
                self.assertEqual(text.count("[couch-pack] inputs: "), 1, text)
                self.assertIn("[couch-pack] inputs: 1 ok, 0 refused, 1 access-denied", text)
                if "--receiver-error" not in args and "--receiver-disconnect" not in args:
                    self.assertIn("[pack] leaving: The host ended the stream", text)
                self.assertEqual([m["type"] for m in messages],
                                 ["join", "renderer", "client-frame-presented", "settings"] + ["input"] * 4)
                if "--input-echo" not in args:
                    (Path(OUTPUT) / "inputs.json").write_text(json.dumps(raw_inputs, indent=2) + "\n")
            elif scenario == "unsupported-protocol":
                self.assertIn("[pack] Unsupported stream protocol (expected render-stream/24)", text)
                self.assertEqual([m["type"] for m in messages], ["join", "renderer"], text)
            elif scenario == "seat-closed":
                self.assertIn("[pack] Connection failed: Seat disconnected", text)
                self.assertIn("[pack] leaving: Lost the connection to the host", text)
                self.assertEqual([m["type"] for m in messages], ["join", "renderer"], text)
            else:
                self.assertIn("Join rejected" if scenario == "rejection" else "Invalid seat route", text)
                if scenario == "rejection":
                    self.assertIn("[pack] leaving: The host did not let you join", text)
                self.assertEqual(len(messages), 1)
        finally:
            server.close()
            for writer in writers:
                writer.close()
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)
            await server.wait_closed()
        if errors:
            raise errors[0]
        return text

    def test_control_sequence_and_epoch_gates_with_missing_settings(self):
        text = self.run_scenario("flow")
        self.assertNotIn(" recv type=", text)
        self.assertNotIn("[couch-pack] input-result:", text)

    def test_input_echo_only_on_tagged_release(self):
        self.run_scenario("flow", args=["--input-echo"], log_name="input-echo")

    def test_custom_seat_settings(self):
        self.run_scenario("flow", settings={"refresh_rate": 37.0, "stretch": False}, log_name="custom-settings")

    def test_receiver_config_defaults(self):
        text = self.run_scenario("flow", log_name="receiver-defaults")
        self.assert_receiver_config(text, "0", "134217728")

    def test_receiver_mounts_directly_in_window(self):
        text = self.run_scenario("flow", log_name="direct-window")
        self.assertIn("[offline] direct-window receiver and content-space overlay", text)

    def test_receiver_failure_leaves_through_api(self):
        packs = Path(__file__).resolve().parents[1] / "packs"
        for script in packs.rglob("*.gd"):
            self.assertNotRegex(script.read_text(), r"\bquit\s*\(", str(script))
        text = self.run_scenario("flow", args=["--receiver-error"], log_name="receiver-error")
        self.assertIn("[pack] Stream ended with an error (code 2)", text)
        self.assertIn("[pack] leaving: The stream stopped unexpectedly", text)

    def test_lost_connection_reason(self):
        text = self.run_scenario("flow", args=["--receiver-disconnect"], log_name="receiver-disconnect")
        self.assertIn("[pack] Stream ended with an error (code 3): live-disconnected", text)
        self.assertIn("[pack] leaving: Lost the connection to the host", text)

    def test_receiver_config_argument_overrides(self):
        text = self.run_scenario("flow", args=["--rs-env=RS_RECEIVER_RECEIVED_MAX_BYTES=4096",
                                              "--rs-env=RS_RECEIVER_MEMORY_BUDGET_BYTES=67108864"],
                                 log_name="receiver-args")
        self.assert_receiver_config(text, "4096", "67108864")

    def test_receiver_config_environment_overrides_arguments(self):
        text = self.run_scenario("flow", {"RS_RECEIVER_RECEIVED_MAX_BYTES": "1048576",
                                          "RS_RECEIVER_MEMORY_BUDGET_BYTES": "268435456"},
                                 args=["--rs-env=RS_RECEIVER_RECEIVED_MAX_BYTES=4096",
                                       "--rs-env=RS_RECEIVER_MEMORY_BUDGET_BYTES=67108864"],
                                 log_name="receiver-env")
        self.assert_receiver_config(text, "1048576", "268435456")

    def test_warm_cache_directory_override(self):
        with tempfile.TemporaryDirectory(dir=OUTPUT) as directory:
            cache = Path(directory) / "custom-cache"
            text = self.run_scenario("flow", args=[f"--rs-env=RS_RECEIVER_CACHE_DIR={cache}"],
                                     log_name="receiver-cache")
            self.assertEqual(self.receiver_config(text)["RS_RECEIVER_CACHE_DIR"], str(cache))
            self.assertTrue(cache.is_dir())

    def receiver_config(self, text):
        prefix = "[offline] receiver-config: "
        line = next(line for line in text.splitlines() if line.startswith(prefix))
        return json.loads(line.removeprefix(prefix))

    def assert_receiver_config(self, text, received_bytes, memory_bytes):
        config = self.receiver_config(text)
        self.assertEqual(config["RS_RECEIVER_RECEIVED_MAX_BYTES"], received_bytes)
        self.assertEqual(config["RS_RECEIVER_MEMORY_BUDGET_BYTES"], memory_bytes)

    def test_diagnostics_environment_opt_in(self):
        text = self.run_scenario("flow", {"COUCH_PACK_DIAGNOSTICS": "1"}, log_name="diagnostics-env")
        self.assertIn("[couch-pack] control recv type=session bytes=", text)
        self.assertIn("[couch-pack] seat recv type=input-result bytes=", text)
        self.assertIn("[couch-pack] input-result: access-denied", text)

    def test_diagnostics_argument_opt_in(self):
        text = self.run_scenario("flow", args=["--rs-env=COUCH_PACK_DIAGNOSTICS=1"], log_name="diagnostics-arg")
        self.assertIn("[couch-pack] control recv type=session bytes=", text)
        self.assertIn("[couch-pack] seat recv type=input-result bytes=", text)

    def test_seat_close_returns_to_hosts(self):
        self.run_scenario("seat-closed")

    def test_join_rejection(self):
        self.run_scenario("rejection")

    def test_rejects_cross_origin_seat_route(self):
        self.run_scenario("invalid-route")

    def test_rejects_unsupported_stream_protocol_before_creating_view(self):
        self.run_scenario("unsupported-protocol", args=["--unsupported-stream-protocol"])

    def test_signed_manifest_metadata(self):
        root = Path(__file__).resolve().parents[2]
        package_json = root / "package.json"
        if not package_json.is_file():
            package_json = root / "frontend/package.json"
        version = json.loads(package_json.read_text())["version"]
        pack_version = os.environ.get("COUCH_PACK_VERSION")
        if not pack_version:
            commit = subprocess.check_output(["git", "rev-parse", "--short", "HEAD"], cwd=root, text=True).strip()
            dirty = subprocess.check_output(["git", "status", "--porcelain"], cwd=root)
            pack_version = f"{version}+{commit}" + (".dirty" if dirty else "")
        # build.sh signs as the release publisher only with an explicit key and no development override.
        if os.environ.get("COUCH_PACK_SIGNING_KEY") and not os.environ.get("COUCH_PACK_DEV_PUBLISHER"):
            publisher = {"id": "couch-coop", "name": "Couch Co-op"}
        else:
            publisher = {"id": "couch-coop-dev", "name": "Couch Co-op (development)"}
        out = OUTPUT / "client-pack"
        envelope = json.loads((out / "manifest.json").read_text())
        self.assertEqual(set(envelope), {"format", "manifest", "signature", "publicKeyPem"})
        self.assertEqual(envelope["format"], 2)
        manifest = json.loads(base64.b64decode(envelope["manifest"], validate=True))
        self.assertEqual(manifest["format"], 3)
        self.assertEqual(manifest["game"], "sts2")
        self.assertEqual(manifest["packId"], "couch-seat")
        self.assertEqual(manifest["packVersion"], pack_version)
        self.assertEqual(manifest["entry"], "res://packs/couch-seat/entry.tscn")
        self.assertEqual(manifest["coreApi"], {"min": 1, "max": 1})
        self.assertEqual([item["key"] for item in manifest["settings"]], ["refresh_rate", "stretch"])
        self.assertEqual(manifest["settings"], SEAT_SETTINGS)
        self.assertEqual(manifest["presets"], [])
        embedded = json.loads((Path(ARGS.project) / "packs/couch-seat/seatSettings.json").read_text())
        self.assertEqual(embedded, manifest["settings"])
        self.assertEqual(manifest["publisher"], publisher)
        self.assertEqual(manifest["renderStream"], ["render-stream/24"])
        pack = (out / f'{manifest["sha256"]}.pck').read_bytes()
        self.assertEqual(len(pack), manifest["size"])
        self.assertEqual(hashlib.sha256(pack).hexdigest(), manifest["sha256"])

    @unittest.skipUnless(ARGS.shell, "native shell build missing")
    def test_signed_pack_mounts_in_shell(self):
        asyncio.run(self.run_shell())

    async def run_shell(self):
        _, serve_pack, fingerprint = ARGS.shell
        self.assertRegex(fingerprint, r"^[0-9a-f]{64}$")
        with (OUTPUT / "shell-serve.log").open("wb") as log:
            server = await asyncio.create_subprocess_exec(
                sys.executable, serve_pack, "--directory", str(OUTPUT), "--port", "0",
                stdout=asyncio.subprocess.PIPE, stderr=log,
            )
            try:
                ready = (await asyncio.wait_for(server.stdout.readline(), 5)).decode().strip()
                self.assertRegex(ready, r"^pack server: http://127\.0\.0\.1:[1-9][0-9]*$")
                base = ready.removeprefix("pack server: ")
                await self.scenario("shell", {}, [f"--pack-base={base}", f"--trust-fingerprint={fingerprint}"], "shell")
            finally:
                if server.returncode is None:
                    with suppress(ProcessLookupError):
                        server.terminate()
                await server.wait()


if __name__ == "__main__":
    unittest.main(argv=[sys.argv[0]], verbosity=2)
