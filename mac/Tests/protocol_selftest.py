#!/usr/bin/env python3
"""
Automated end-to-end protocol & security self-test for PicoSpatialFileLinkMac.
Runs on macOS CI (macos-latest) without requiring a physical PICO headset.
"""
import hashlib
import hmac
import http.client
import http.server
import json
import os
import queue
import socket
import subprocess
import sys
import tempfile
import threading
import time
import urllib.parse


def find_free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def hmac_hex(secret: str, msg: str) -> str:
    return hmac.new(secret.encode("utf-8"), msg.encode("utf-8"), hashlib.sha256).hexdigest()


def http_json(port: int, method: str, path: str, body=None, headers=None):
    conn = http.client.HTTPConnection("127.0.0.1", port, timeout=8)
    hdrs = dict(headers or {})
    data = None
    if body is not None:
        data = json.dumps(body).encode("utf-8")
        hdrs["Content-Type"] = "application/json; charset=utf-8"
    conn.request(method, path, body=data, headers=hdrs)
    resp = conn.getresponse()
    raw = resp.read()
    conn.close()
    parsed = None
    try:
        parsed = json.loads(raw.decode("utf-8"))
    except Exception:
        parsed = raw.decode("utf-8", errors="replace")
    return resp.status, parsed


def start_headless(bin_path: str, port: int, config_path: str, out_dir: str, extra_args=None):
    cmd = [
        bin_path,
        "--headless-test",
        "--no-udp",
        "--port", str(port),
        "--config", config_path,
        "--out-dir", out_dir,
    ] + list(extra_args or [])
    proc = subprocess.Popen(
        cmd,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        bufsize=1,
    )
    stderr_lines = []

    def drain_err():
        assert proc.stderr is not None
        for line in proc.stderr:
            stderr_lines.append(line.rstrip("\n"))

    t_err = threading.Thread(target=drain_err, daemon=True)
    t_err.start()

    ready_line = ""
    deadline = time.time() + 10.0
    assert proc.stdout is not None
    while time.time() < deadline:
        line = proc.stdout.readline()
        if line:
            ready_line = line.strip()
            if ready_line.startswith("READY port="):
                break
        elif proc.poll() is not None:
            break
    if not ready_line.startswith("READY port="):
        proc.kill()
        raise RuntimeError(f"Headless server failed to start. stdout={ready_line!r}, stderr={stderr_lines}")
    actual_port = int(ready_line.split("=", 1)[1])
    return proc, actual_port, stderr_lines


class MockVrHandler(http.server.BaseHTTPRequestHandler):
    vr_token = "mock-vr-token-999"

    def log_message(self, fmt, *args):
        pass

    def do_GET(self):
        parsed = urllib.parse.urlparse(self.path)
        qs = urllib.parse.parse_qs(parsed.query)
        token = self.headers.get("X-Bridge-Token") or (qs.get("token") or [""])[0]
        if token != self.vr_token:
            self.send_response(401)
            self.end_headers()
            return
        if parsed.path != "/api/file":
            self.send_response(404)
            self.end_headers()
            return
        fpath = (qs.get("path") or [""])[0]
        if fpath == "/sdcard/hello.txt":
            payload = b"NEW-VR-PAYLOAD-12345"
            self.send_response(200)
            self.send_header("Content-Type", "text/plain")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
        elif fpath == "/sdcard/evil.txt":
            payload = b"TRAVERSAL-SANITIZED-OK"
            self.send_response(200)
            self.send_header("Content-Type", "text/plain")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
        elif fpath == "/sdcard/truncated.bin":
            # Advertise 1024 bytes, close after 10 bytes to verify integrity guard
            self.send_response(200)
            self.send_header("Content-Type", "application/octet-stream")
            self.send_header("Content-Length", "1024")
            self.end_headers()
            self.wfile.write(b"0123456789")
            self.wfile.flush()
        else:
            self.send_response(404)
            self.end_headers()


def start_sse_listener(port: int, token: str):
    ev_queue = queue.Queue()
    stop_flag = threading.Event()

    def worker():
        s = socket.create_connection(("127.0.0.1", port), timeout=10)
        req = (
            f"GET /api/events?token={token} HTTP/1.1\r\n"
            f"Host: 127.0.0.1:{port}\r\n"
            f"Accept: text/event-stream\r\n\r\n"
        ).encode("utf-8")
        s.sendall(req)
        s.settimeout(0.5)
        buf = b""
        cur_event = None
        while not stop_flag.is_set():
            try:
                chunk = s.recv(4096)
                if not chunk:
                    break
                buf += chunk
                while b"\n" in buf:
                    line, buf = buf.split(b"\n", 1)
                    text = line.decode("utf-8", errors="replace").strip()
                    if text.startswith("event:"):
                        cur_event = text.split(":", 1)[1].strip()
                    elif text.startswith("data:"):
                        raw = text.split(":", 1)[1].strip()
                        try:
                            ev_queue.put((cur_event, json.loads(raw)))
                        except Exception:
                            ev_queue.put((cur_event, raw))
            except socket.timeout:
                continue
            except Exception:
                break
        try:
            s.close()
        except Exception:
            pass

    t = threading.Thread(target=worker, daemon=True)
    t.start()
    return ev_queue, stop_flag


def wait_sse_event(ev_queue: queue.Queue, event_name: str, expected_state: str, timeout: float = 8.0):
    deadline = time.time() + timeout
    seen = []
    while time.time() < deadline:
        try:
            name, data = ev_queue.get(timeout=0.3)
            seen.append((name, data))
            if name == event_name and isinstance(data, dict) and data.get("state") == expected_state:
                return data
        except queue.Empty:
            continue
    raise AssertionError(f"Timed out waiting for SSE {event_name} state={expected_state}; seen={seen}")


def main():
    if len(sys.argv) < 2:
        print("Usage: protocol_selftest.py <path-to-PicoSpatialFileLinkMac>", file=sys.stderr)
        sys.exit(2)
    bin_path = os.path.abspath(sys.argv[1])
    assert os.path.isfile(bin_path), f"Binary not found: {bin_path}"

    with tempfile.TemporaryDirectory(prefix="pico_mac_test_") as tmp:
        cfg_path = os.path.join(tmp, "config.json")
        out_dir = os.path.join(tmp, "exports")
        os.makedirs(out_dir, exist_ok=True)

        # 1. Verify --probe JSON
        probe_out = subprocess.check_output([bin_path, "--probe", "--config", cfg_path], text=True).strip()
        probe = json.loads(probe_out)
        assert probe["ok"] is True, probe
        assert probe["platform"] == "macos", probe
        assert probe["pcPort"] == 19765, probe
        assert probe["vrPort"] == 19766, probe
        assert probe["udpDiscoveryPort"] == 19767, probe
        print("[PASS] 1. --probe returns valid macOS JSON metadata")

        # 2. Start instance 1 with auto-approve to simulate first-time pairing
        port1 = find_free_port()
        proc1, port1, err1 = start_headless(bin_path, port1, cfg_path, out_dir, ["--auto-approve-pair"])
        try:
            st, ping = http_json(port1, "GET", "/api/ping")
            assert st == 200 and ping["ok"] is True and ping["protocolVersion"] == 3, (st, ping)
            assert "token" not in ping, "ping must NEVER expose session token"
            ch1 = ping["pairChallenge"]
            assert len(ch1) >= 16, ch1
            print("[PASS] 2. /api/ping issues challenge without exposing token")

            # Unauthenticated routes must return 401
            for method, route in [
                ("GET", "/api/events"),
                ("GET", "/api/pc/file?dragId=x&index=0"),
                ("POST", "/api/pc/open-settings"),
                ("POST", "/api/vr/selection"),
            ]:
                st_u, _ = http_json(port1, method, route, body={} if method == "POST" else None)
                assert st_u == 401, f"{method} {route} expected 401, got {st_u}"
            print("[PASS] 3. Unauthenticated endpoints strictly enforce 401")

            # First-time pair approval
            st_p, pair1 = http_json(port1, "POST", "/api/pair/request", body={
                "deviceId": "vr-ci-device-01",
                "deviceName": "PICO-CI",
                "pairChallenge": ch1,
                "pairProof": "",
            })
            assert st_p == 200 and pair1["authorized"] is True, (st_p, pair1)
            tok1 = pair1["token"]
            secret1 = pair1["pairSecret"]
            expected_pc_proof1 = hmac_hex(secret1, f"pc|{ch1}|{tok1}")
            assert pair1.get("pcProof") == expected_pc_proof1, (pair1, expected_pc_proof1)

            with open(cfg_path, "r", encoding="utf-8") as f:
                saved_cfg = json.load(f)
            assert saved_cfg["trustedDeviceSecrets"]["vr-ci-device-01"] == secret1
            print("[PASS] 4. First-time pairing issues token, pairSecret, valid pcProof, and persists secret")

            # 4b. SAME-PROCESS immediate post-approval security tests (no unauthenticated retry bypass!)
            _, ping_same1 = http_json(port1, "GET", "/api/ping")
            st_empty, resp_empty = http_json(port1, "POST", "/api/pair/request", body={
                "deviceId": "vr-ci-device-01",
                "deviceName": "PICO-CI",
                "pairChallenge": ping_same1["pairChallenge"],
                "pairProof": "",
            })
            assert st_empty == 403 and "pairSecret" not in resp_empty and "token" not in resp_empty, (st_empty, resp_empty)

            _, ping_same2 = http_json(port1, "GET", "/api/ping")
            st_wrong, resp_wrong = http_json(port1, "POST", "/api/pair/request", body={
                "deviceId": "vr-ci-device-01",
                "deviceName": "PICO-CI",
                "pairChallenge": ping_same2["pairChallenge"],
                "pairProof": "f" * 64,
            })
            assert st_wrong == 403 and "pairSecret" not in resp_wrong and "token" not in resp_wrong, (st_wrong, resp_wrong)

            # Valid HMAC in the same process immediately after approval must work without re-sending pairSecret
            _, ping_same3 = http_json(port1, "GET", "/api/ping")
            ch_same3 = ping_same3["pairChallenge"]
            st_same_ok, resp_same_ok = http_json(port1, "POST", "/api/pair/request", body={
                "deviceId": "vr-ci-device-01",
                "deviceName": "PICO-CI",
                "pairChallenge": ch_same3,
                "pairProof": hmac_hex(secret1, f"vr-ci-device-01|{ch_same3}"),
            })
            assert st_same_ok == 200 and resp_same_ok["authorized"] is True, (st_same_ok, resp_same_ok)
            assert "pairSecret" not in resp_same_ok, "Same-process reconnect must NEVER re-transmit pairSecret"
            assert resp_same_ok.get("pcProof") == hmac_hex(secret1, f"pc|{ch_same3}|{resp_same_ok['token']}")
            print("[PASS] 4b. Same-process immediate post-approval blocks empty/invalid proofs and omits pairSecret")
        finally:
            proc1.terminate()
            proc1.wait(timeout=5)

        # 3. Start instance 2 with --auto-deny-pair: ONLY valid HMAC reconnect may succeed
        port2 = find_free_port()
        proc2, port2, err2 = start_headless(bin_path, port2, cfg_path, out_dir, ["--auto-deny-pair"])

        # Start mock VR file server
        vr_port = find_free_port()
        vr_server = http.server.ThreadingHTTPServer(("127.0.0.1", vr_port), MockVrHandler)
        threading.Thread(target=vr_server.serve_forever, daemon=True).start()

        sse_stop = None
        try:
            # 5. Wrong HMAC proof must fail with 403
            _, ping_bad = http_json(port2, "GET", "/api/ping")
            ch_bad = ping_bad["pairChallenge"]
            st_bad, _ = http_json(port2, "POST", "/api/pair/request", body={
                "deviceId": "vr-ci-device-01",
                "deviceName": "PICO-CI",
                "pairChallenge": ch_bad,
                "pairProof": "0" * 64,
            })
            assert st_bad == 403, f"Invalid HMAC must return 403, got {st_bad}"
            print("[PASS] 5. Invalid HMAC proof rejected with 403")

            # 6. Valid HMAC proof reconnects silently without re-sending pairSecret
            _, ping2 = http_json(port2, "GET", "/api/ping")
            ch2 = ping2["pairChallenge"]
            proof2 = hmac_hex(secret1, f"vr-ci-device-01|{ch2}")
            st_ok, pair2 = http_json(port2, "POST", "/api/pair/request", body={
                "deviceId": "vr-ci-device-01",
                "deviceName": "PICO-CI",
                "pairChallenge": ch2,
                "pairProof": proof2,
            })
            assert st_ok == 200 and pair2["authorized"] is True, (st_ok, pair2)
            assert "pairSecret" not in pair2, "pairSecret must NOT be re-transmitted on reconnect"
            tok2 = pair2["token"]
            assert pair2.get("pcProof") == hmac_hex(secret1, f"pc|{ch2}|{tok2}")
            print("[PASS] 6. Mutual HMAC reconnect succeeds with valid pcProof and omits pairSecret")

            # 7. Replay of consumed challenge must fail with 403
            st_rep, _ = http_json(port2, "POST", "/api/pair/request", body={
                "deviceId": "vr-ci-device-01",
                "deviceName": "PICO-CI",
                "pairChallenge": ch2,
                "pairProof": proof2,
            })
            assert st_rep == 403, f"Replayed challenge must return 403, got {st_rep}"
            print("[PASS] 7. Challenge replay rejected with 403")

            # 8. Open SSE stream & verify /api/pc/open-settings
            ev_q, sse_stop = start_sse_listener(port2, tok2)
            time.sleep(0.35)
            auth_hdr = {"X-Bridge-Token": tok2}
            st_os, os_resp = http_json(port2, "POST", "/api/pc/open-settings", body={}, headers=auth_hdr)
            assert st_os == 200 and os_resp["ok"] is True
            time.sleep(0.2)
            assert any("[EVENT] open-settings" in ln for ln in err2), f"Missing open-settings event in {err2}"
            print("[PASS] 8. Authenticated /api/pc/open-settings triggers settings callback")

            # 9. VR -> Mac atomic non-overwriting export + path traversal sanitization + stale seq guard
            existing_file = os.path.join(out_dir, "hello.txt")
            with open(existing_file, "wb") as f:
                f.write(b"EXISTING-DO-NOT-OVERWRITE")

            st_sel, sel_resp = http_json(port2, "POST", "/api/vr/selection", headers=auth_hdr, body={
                "seq": 10,
                "vrHost": "127.0.0.1",
                "vrPort": vr_port,
                "vrToken": MockVrHandler.vr_token,
                "files": [
                    {"path": "/sdcard/hello.txt", "name": "hello.txt", "relativePath": "hello.txt", "bytes": 20},
                    {"path": "/sdcard/evil.txt", "name": "evil.txt", "relativePath": "../../escape.txt", "bytes": 22},
                ],
                "dirs": [],
            })
            assert st_sel == 200 and sel_resp["ok"] is True

            # Stale seq must be ignored
            st_stale, stale_resp = http_json(port2, "POST", "/api/vr/selection", headers=auth_hdr, body={
                "seq": 5,
                "vrHost": "127.0.0.1",
                "vrPort": vr_port,
                "vrToken": MockVrHandler.vr_token,
                "files": [],
            })
            assert st_stale == 200 and stale_resp.get("stale") is True, stale_resp

            st_exp, _ = http_json(port2, "POST", "/api/test/confirm-export", headers=auth_hdr, body={
                "targetDir": out_dir,
                "targetLabel": "CI测试目录",
            })
            assert st_exp == 200
            done_ev = wait_sse_event(ev_q, "vr-export-progress", "done", timeout=10.0)
            assert done_ev["done"] == 2, done_ev

            with open(existing_file, "rb") as f:
                assert f.read() == b"EXISTING-DO-NOT-OVERWRITE", "Existing file was overwritten!"
            copy_file = os.path.join(out_dir, "hello (1).txt")
            assert os.path.isfile(copy_file), f"Expected unique copy {copy_file}; dir={os.listdir(out_dir)}"
            with open(copy_file, "rb") as f:
                assert f.read() == b"NEW-VR-PAYLOAD-12345"

            # Path traversal must NOT escape out_dir
            assert not os.path.exists(os.path.join(tmp, "escape.txt")), "Path traversal escaped out_dir!"
            safe_escape = os.path.join(out_dir, "escape.txt")
            assert os.path.isfile(safe_escape), f"Sanitized file missing; dir={os.listdir(out_dir)}"
            with open(safe_escape, "rb") as f:
                assert f.read() == b"TRAVERSAL-SANITIZED-OK"
            print("[PASS] 9. VR -> Mac atomic non-overwriting transfer, stale seq guard & traversal sanitization verified")

            # 9b. Indeterminate Finder target must STOP transfer and NOT write any files
            st_ind, _ = http_json(port2, "POST", "/api/vr/selection", headers=auth_hdr, body={
                "seq": 100,
                "vrHost": "127.0.0.1",
                "vrPort": vr_port,
                "vrToken": MockVrHandler.vr_token,
                "files": [
                    {"path": "/sdcard/hello.txt", "name": "should_not_write.txt", "relativePath": "should_not_write.txt", "bytes": 20},
                ],
                "dirs": [],
            })
            assert st_ind == 200
            st_ind_exp, _ = http_json(port2, "POST", "/api/test/confirm-export", headers=auth_hdr, body={
                "targetKind": "indeterminate",
                "targetDir": "",
                "targetLabel": "无法确认目标访达窗口",
            })
            assert st_ind_exp == 200
            time.sleep(0.35)
            assert not os.path.exists(os.path.join(out_dir, "should_not_write.txt")), "Indeterminate target must NOT write files!"
            assert any("停止发送" in ln for ln in err2), f"Missing stop warning in {err2}"
            print("[PASS] 9b. Indeterminate Finder window strictly stops transfer without writing")

            # 10. Truncated transfer must fail cleanly and delete temp .part file
            st_sel2, _ = http_json(port2, "POST", "/api/vr/selection", headers=auth_hdr, body={
                "seq": 101,
                "vrHost": "127.0.0.1",
                "vrPort": vr_port,
                "vrToken": MockVrHandler.vr_token,
                "files": [
                    {"path": "/sdcard/truncated.bin", "name": "truncated.bin", "relativePath": "truncated.bin", "bytes": 1024},
                ],
                "dirs": [],
            })
            assert st_sel2 == 200
            st_exp2, _ = http_json(port2, "POST", "/api/test/confirm-export", headers=auth_hdr, body={
                "targetDir": out_dir,
                "targetLabel": "CI测试目录",
            })
            assert st_exp2 == 200
            err_ev = wait_sse_event(ev_q, "vr-export-progress", "error", timeout=10.0)
            assert err_ev["done"] == 0, err_ev
            leftover = [fn for fn in os.listdir(out_dir) if "truncated" in fn or fn.endswith(".part")]
            assert not leftover, f"Truncated transfer left garbage files: {leftover}"
            print("[PASS] 10. Truncated HTTP body rejected with Content-Length check and .part cleaned up")

            # 11. Mac -> VR direction: selection -> SSE pc-drag-active -> GET /api/pc/file -> POST /api/pc/drag-complete
            mac_sample = os.path.join(tmp, "mac_to_vr.txt")
            sample_bytes = b"MAC-TO-VR-STREAM-PAYLOAD-OK-2026"
            with open(mac_sample, "wb") as f:
                f.write(sample_bytes)
            st_msel, _ = http_json(port2, "POST", "/api/test/select-files", headers=auth_hdr, body={"paths": [mac_sample]})
            assert st_msel == 200

            drag_ev = None
            deadline_m = time.time() + 6.0
            while time.time() < deadline_m:
                try:
                    ev_n, ev_d = ev_q.get(timeout=0.3)
                    if ev_n == "pc-drag-active" and isinstance(ev_d, dict):
                        drag_ev = ev_d
                        break
                except queue.Empty:
                    continue
            assert drag_ev is not None and len(drag_ev["files"]) == 1, drag_ev
            drag_id = drag_ev["dragId"]
            conn_dl = http.client.HTTPConnection("127.0.0.1", port2, timeout=8)
            conn_dl.request("GET", f"/api/pc/file?dragId={drag_id}&index=0&token={tok2}")
            dl_resp = conn_dl.getresponse()
            dl_bytes = dl_resp.read()
            conn_dl.close()
            assert dl_resp.status == 200 and dl_bytes == sample_bytes, (dl_resp.status, dl_bytes)
            st_done_m, _ = http_json(port2, "POST", "/api/pc/drag-complete", headers=auth_hdr, body={
                "dragId": drag_id,
                "done": True,
                "okCount": 1,
                "targetLabel": "文件互通",
            })
            assert st_done_m == 200
            print("[PASS] 11. Mac -> VR SSE pc-drag-active + /api/pc/file byte-exact streaming + drag-complete verified")
        finally:
            if sse_stop is not None:
                sse_stop.set()
            vr_server.shutdown()
            proc2.terminate()
            proc2.wait(timeout=5)

    print("ALL MACOS PROTOCOL & SECURITY TESTS PASSED")


if __name__ == "__main__":
    main()
