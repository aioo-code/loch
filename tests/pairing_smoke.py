import argparse
import base64
import hashlib
import contextlib
import json
import os
import re
import secrets
import socket
import ssl
import subprocess
import tempfile
import time
import urllib.error
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from urllib.parse import urlsplit

from playwright.sync_api import expect, sync_playwright


ROOT = Path(__file__).resolve().parents[1]
BUILD = ROOT / "src/LanDeviceBridge.Host/bin/x64/Debug/net10.0/LanDeviceBridge.Host.dll"
EDGE = Path(os.environ["ProgramFiles(x86)"]) / "Microsoft/Edge/Application/msedge.exe"


def reserved_ports(count):
    with contextlib.ExitStack() as stack:
        result = []
        for _ in range(count):
            bound = stack.enter_context(socket.socket())
            bound.bind(("127.0.0.1", 0))
            result.append(bound.getsockname()[1])
        return result


def call(url, *, payload=None, headers=None, tls=None, method=None, expected=200):
    body = json.dumps(payload).encode() if payload is not None else None
    request = urllib.request.Request(url, body, headers or {}, method=method)
    try:
        with urllib.request.urlopen(request, context=tls, timeout=3) as response:
            assert response.status == expected, (url, response.status)
            if response.headers.get_content_type() == "application/json":
                return json.load(response)
            return response.read()
    except urllib.error.HTTPError as error:
        assert error.code == expected, (url, error.code, expected)


def wait_for_host(process, origin, tls, logfile):
    deadline = time.monotonic() + 15
    last_error = None
    while time.monotonic() < deadline and process.poll() is None:
        try:
            assert b"/app.js" in call(origin, tls=tls)
            return
        except urllib.error.URLError as error:
            last_error = error
            time.sleep(0.2)
    raise RuntimeError(logfile.read_text(encoding="utf-8", errors="replace")) from last_error


def browser_certificate_pin(port, address="127.0.0.1"):
    openssl = Path(os.environ["ProgramFiles"]) / "Git/usr/bin/openssl.exe"
    cert = ssl.get_server_certificate((address, port)).encode()
    public_key = subprocess.check_output([str(openssl), "x509", "-pubkey", "-noout"], input=cert)
    der = subprocess.check_output([str(openssl), "pkey", "-pubin", "-outform", "DER"], input=public_key)
    return base64.b64encode(hashlib.sha256(der).digest()).decode()



def record_video(tool, work, port, device, filename, environment):
    output = work / (filename + ".h264")
    result = subprocess.run(["dotnet", str(tool), str(port), device, str(output), "1"],
                            env=environment, capture_output=True, text=True,
                            timeout=32, creationflags=subprocess.CREATE_NO_WINDOW)
    assert result.returncode == 0, (result.stdout, result.stderr)
    return output.read_bytes()


def decode_frame(page, data):
    units = re.split(rb"\x00\x00(?:\x00)?\x01", data)
    types = {unit[0] & 31 for unit in units if unit}
    assert {5, 7, 8}.issubset(types), types
    sps = next(unit for unit in units if unit and unit[0] & 31 == 7)
    codec = "avc1." + sps[1:4].hex()
    width, height = page.evaluate("""async ({codec, data}) => {
      let dims = [];
      let failure;
      const decoder = new VideoDecoder({
        output: frame => { dims = [frame.displayWidth, frame.displayHeight]; frame.close(); },
        error: error => { failure = error; }
      });
      try {
        decoder.configure({codec});
        decoder.decode(new EncodedVideoChunk({type: 'key', timestamp: 0, data: Uint8Array.from(data)}));
        await decoder.flush();
        if (failure) throw failure;
        return dims;
      } finally { if (decoder.state !== 'closed') decoder.close(); }
    }""", {"codec": codec, "data": list(data)})
    assert (width, height) == (320, 240), (width, height)


def run(check_video=False):
    runtime = ROOT / ".runtime"
    runtime.mkdir(exist_ok=True)
    work = Path(tempfile.mkdtemp(prefix="pairing-smoke-", dir=runtime))
    client = work / "client"
    if check_video:
        subprocess.run(["dotnet", "build", str(ROOT / "tools/ReceiveVideo.cs"), "-o", str(client), "-v", "quiet"],
                       check=True, timeout=90, creationflags=subprocess.CREATE_NO_WINDOW)
    a_port, a_api, b_port, b_api = reserved_ports(4)
    a_origin = f"https://127.0.0.1:{a_port}"
    b_origin = f"https://127.0.0.1:{b_port}"
    a_local = f"http://127.0.0.1:{a_api}/local/v1/"
    b_local = f"http://127.0.0.1:{b_api}/local/v1/"
    env = {
        **os.environ,
        "BRIDGE_ADDRESS": "127.0.0.1",
        "BRIDGE_CERTIFICATE": str(work / "bridge.pfx"),
        "BRIDGE_CERTIFICATE_PASSWORD": secrets.token_hex(24),
        "BRIDGE_WEB_ROOT": str(ROOT / "web/dist"),
        "BRIDGE_LOCAL_TOKEN": secrets.token_hex(32),
        "BRIDGE_WEB_ORIGIN": a_origin,
    }
    admin = {"Authorization": "Bearer " + env["BRIDGE_LOCAL_TOKEN"]}
    subprocess.run(["dotnet", str(BUILD), "certificate", str(work)],
                   env=env, check=True, stdout=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW)

    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    tls.load_verify_locations(cadata=ssl.DER_cert_to_PEM_cert((work / "bridge-root.cer").read_bytes()))

    def invite(endpoint):
        code = call(endpoint + "invitation", method="POST", headers=admin)["code"]
        assert re.fullmatch(r"[0-9]{6}", code)
        return code

    def start(stack, name, lan, local, origin):
        log = work / f"{name}-{time.monotonic_ns()}.log"
        output = stack.enter_context(log.open("wb"))
        process_env = {**env, "BRIDGE_LAN_PORT": str(lan), "BRIDGE_LOCAL_PORT": str(local),
                       "BRIDGE_PAIRING_STORE": str(work / (name + "-pairings.json"))}
        process = subprocess.Popen(["dotnet", str(BUILD)], env=process_env, stdout=output,
                                   stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW)

        def cleanup():
            if process.poll() is None:
                process.terminate()
            process.wait(timeout=10)

        stack.callback(cleanup)
        wait_for_host(process, origin, tls, log)
        return process

    with contextlib.ExitStack() as stack:
        host_a = start(stack, "host-a", a_port, a_api, a_origin)
        host_b = start(stack, "host-b", b_port, b_api, b_origin)
        a_code = invite(a_local)
        b_code = invite(b_local)
        call(a_local + "devices", expected=401)
        call(a_origin + "/local/v1/devices", headers=admin, tls=tls, expected=404)
        call(b_origin + "/device/v1/pair",
             payload={"code": b_code, "name": "Rejected"},
             headers={"Origin": "https://192.168.200.20:8040", "Content-Type": "application/json"},
             tls=tls, expected=403)
        wrong = "000000" if b_code != "000000" else "000001"
        for candidate in [wrong] * 8 + [b_code]:
            call(b_origin + "/device/v1/pair", payload={"code": candidate, "name": "Rejected"},
                 headers={"Origin": a_origin, "Content-Type": "application/json"}, tls=tls, expected=401)
        b_code = invite(b_local)

        with sync_playwright() as playwright:
            browser_args = ["--ignore-certificate-errors-spki-list=" + browser_certificate_pin(a_port)]
            profile = str(work / "phone-profile")
            def open_phone():
                return playwright.chromium.launch_persistent_context(profile, executable_path=str(EDGE),
                    headless=True, args=browser_args, viewport={"width": 390, "height": 820})

            context = open_phone()
            sibling_browser = playwright.chromium.launch(executable_path=str(EDGE), headless=True, args=browser_args)
            if check_video:
                context.add_init_script("""
                    window.lochTestPeers = [];
                    window.lochTestCapture = [];
                    const NativePeer = RTCPeerConnection;
                    window.RTCPeerConnection = class extends NativePeer {
                      constructor(...args) {
                        super(...args);
                        window.lochTestPeers.push(this);
                      }
                    };
                    navigator.mediaDevices.getUserMedia = async options => {
                      if (!options.video || options.audio) throw new Error('Expected a camera-only request');
                      window.lochTestCapture.push('started');
                      const canvas = document.createElement('canvas');
                      canvas.width = 320; canvas.height = 240;
                      const context = canvas.getContext('2d');
                      let x = 0;
                      const draw = () => {
                        context.fillStyle = '#444'; context.fillRect(0, 0, 320, 240);
                        context.fillStyle = '#eee'; context.fillRect(x++ % 256, 60, 64, 120);
                      };
                      draw();
                      const timer = setInterval(draw, 50);
                      const stream = canvas.captureStream(20);
                      const track = stream.getVideoTracks()[0];
                      const stop = track.stop.bind(track);
                      track.stop = () => { clearInterval(timer); stop(); window.lochTestCapture.push('ended'); };
                      return stream;
                    };
""")
            destinations = set()
            context.on("request", lambda request: destinations.add(urlsplit(request.url).netloc))
            page = context.new_page()
            page.on("pageerror", lambda error: print("Browser error:", error))
            page.on("response", lambda response: print("Pair HTTP:", response.status)
                    if response.url.endswith("/device/v1/pair") else None)
            page.on("console", lambda message: print("Browser console:", message.text)
                    if message.type == "error" else None)
            def load_existing_device(page, origin, code, name):
                grant = call(origin + "/device/v1/pair",
                    payload={"code": code, "name": name},
                    headers={"Origin": a_origin, "Content-Type": "application/json"}, tls=tls)
                page.evaluate("""pair => localStorage.setItem('loch:pairing:' + pair.origin, JSON.stringify(pair))""",
                    {"origin": origin, "token": grant["token"]})
                page.reload()

            page.goto(a_origin + "/join")
            assert page.evaluate("window.isSecureContext")
            expect(page.get_by_role("heading", name="加入频道")).to_be_visible()
            expect(page.get_by_label("配对码或链接")).to_have_count(0)
            page.get_by_role("button", name="设置", exact=True).click()
            expect(page).to_have_url(a_origin + "/settings")
            load_existing_device(page, a_origin, a_code, "测试 Web A")
            try:
                expect(page.get_by_text("已连接", exact=True)).to_have_count(1)
            except AssertionError:
                print("Page:", page.locator("main").inner_text())
                raise
            assert page.evaluate("navigator.serviceWorker.ready.then(() => true)")
            icon = page.get_by_role("heading", name="Loch").locator("img")
            icon.evaluate("image => image.decode()")
            assert icon.evaluate("image => image.naturalWidth") == 128
            assert page.evaluate("""async () => {
              const manifest = await (await fetch('/app.webmanifest')).json();
              const installedIcons = await Promise.all(manifest.icons.map(async icon => {
                const response = await caches.match(icon.src);
                const image = await createImageBitmap(await response.blob());
                const size = `${image.width}x${image.height}`;
                image.close();
                return icon.sizes === size;
              }));
              return manifest.short_name === 'Loch' && installedIcons.length === 2 && installedIcons.every(Boolean)
                && document.querySelector('[rel="apple-touch-icon"]').getAttribute('href') === manifest.icons[0].src;
            }""")

            call(a_origin + "/device/v1/pair",
                 payload={"code": a_code, "name": "Replay"},
                 headers={"Origin": a_origin, "Content-Type": "application/json"}, tls=tls, expected=401)

            expect(page.get_by_role("heading", name="配对电脑")).to_have_count(0)
            expect(page.get_by_role("button", name="收听电脑声音")).to_be_disabled()
            expect(page.get_by_text("等待电脑开启声音共享")).to_be_visible()
            load_existing_device(page, b_origin, b_code, "测试 Web A")
            expect(page.get_by_text("已连接", exact=True)).to_have_count(2)

            sibling = sibling_browser.new_page()
            sibling.goto(a_origin + "/settings")
            load_existing_device(sibling, a_origin, invite(a_local), "测试 Web B")
            expect(sibling.get_by_text("已连接", exact=True)).to_have_count(1)

            a_devices = call(a_local + "devices", headers=admin)
            b_devices = call(b_local + "devices", headers=admin)
            assert {device["name"] for device in a_devices if device["online"]} == {"测试 Web A", "测试 Web B"}
            assert {device["name"] for device in b_devices if device["online"]} == {"测试 Web A"}
            if check_video:
                assert not any(device["videoActive"] for device in a_devices + b_devices)
                page.bring_to_front()
                share_buttons = page.get_by_role("button", name="共享摄像头", exact=True)
                expect(share_buttons).to_have_count(2)
                share_buttons.nth(0).click()
                page.get_by_role("button", name="共享摄像头", exact=True).click()
                try:
                    expect(page.get_by_text("摄像头共享中", exact=True)).to_have_count(2, timeout=20000)
                except AssertionError:
                    print(page.locator("main").inner_text())
                    print(page.evaluate("""() => ({capture: window.lochTestCapture, peers: window.lochTestPeers.map(p => ({
                      connection: p.connectionState, ice: p.iceConnectionState,
                      local: p.localDescription?.sdp.split('\r\n').filter(line => line.startsWith('a=candidate')),
                      remote: p.remoteDescription?.sdp.split('\r\n').filter(line => line.startsWith('a=candidate'))
                    }))})"""))
                    raise
                assert page.evaluate("window.lochTestCapture") == ["started"]
                pairs = page.evaluate("""async () => Promise.all(window.lochTestPeers.map(async peer => {
                  const report = await peer.getStats();
                  const transport = [...report.values()].find(value => value.selectedCandidatePairId);
                  const pair = report.get(transport.selectedCandidatePairId);
                  return [report.get(pair.localCandidateId).candidateType, report.get(pair.remoteCandidateId).candidateType];
                }))""")
                assert len(pairs) == 2 and all(kind in ("host", "prflx") for pair in pairs for kind in pair), pairs
                a_id = next(device["id"] for device in a_devices if device["name"] == "测试 Web A")
                b_id = b_devices[0]["id"]
                assert {device["id"] for device in call(a_local + "devices", headers=admin)
                        if device["videoActive"]} == {a_id}
                assert call(b_local + "devices", headers=admin)[0]["videoActive"]
                call(a_local + f"devices/{a_id}/video", expected=401)
                program = client / "ReceiveVideo.dll"
                with ThreadPoolExecutor(max_workers=3) as pool:
                    pending = [
                        pool.submit(record_video, program, work, a_api, a_id, "first-subscriber", env),
                        pool.submit(record_video, program, work, a_api, a_id, "second-subscriber", env),
                        pool.submit(record_video, program, work, b_api, b_id, "second-host", env),
                    ]
                    for capture in pending:
                        decode_frame(page, capture.result())
                page.screenshot(path=str(work / "camera-390.png"))
                first_host = page.locator(".connection-card").filter(has_text=a_origin)
                first_host.get_by_role("button", name="停止共享摄像头", exact=True).click()
                expect(page.get_by_text("摄像头共享中", exact=True)).to_have_count(1)
                decode_frame(page, record_video(program, work, b_api, b_id, "remaining-host", env))
                page.get_by_role("button", name="停止共享摄像头", exact=True).click()
                expect(page.get_by_text("摄像头共享已停止", exact=True)).to_have_count(2)
                assert page.evaluate("window.lochTestCapture") == ["started", "ended"]
                print(f"PASS: WebRTC host candidates {pairs}, single capture, two hosts, H.264 readback and decoding", flush=True)

            page.set_viewport_size({"width": 360, "height": 800})
            assert page.evaluate("document.documentElement.scrollWidth === innerWidth")
            phone_volume = page.locator(".connection-card").filter(has_text=a_origin).get_by_role("slider", name="手机收听音量")
            other_volume = page.locator(".connection-card").filter(has_text=b_origin).get_by_role("slider", name="手机收听音量")
            expect(phone_volume).to_have_attribute("aria-valuenow", "200")
            phone_volume.press("End")
            expect(phone_volume).to_have_attribute("aria-valuenow", "400")
            expect(other_volume).to_have_attribute("aria-valuenow", "200")
            for rect in page.locator(".media-row button").evaluate_all(
                    "buttons => buttons.map(button => button.getBoundingClientRect().height)"):
                assert rect >= 44, rect
            page.screenshot(path=str(work / "pwa-360.png"))
            for destination in destinations:
                assert destination.startswith("127.0.0.1:"), destination

            host_a.terminate()
            host_a.wait(timeout=10)
            expect(page.get_by_text("已断开", exact=True)).to_have_count(1)
            try:
                expect(page.get_by_text("已连接", exact=True)).to_have_count(1)
            except AssertionError:
                print("Page:", page.locator("main").inner_text())
                raise
            assert call(b_local + "devices", headers=admin)[0]["online"]
            host_a = start(stack, "host-a", a_port, a_api, a_origin)
            expect(page.get_by_text("已连接", exact=True)).to_have_count(2, timeout=12000)
            expect(sibling.get_by_text("已连接", exact=True)).to_be_visible(timeout=12000)
            assert {item["id"] for item in call(a_local + "devices", headers=admin)} == {item["id"] for item in a_devices}
            print("PASS: host restart kept device identities and phones reconnected", flush=True)

            card = page.locator(".connection-card").filter(has_text=b_origin)
            menu = card.locator("summary")
            menu.click()
            card.get_by_role("button", name="断开连接").click()
            expect(card.get_by_role("button", name="重连")).to_be_visible()
            assert len(call(b_local + "devices", headers=admin)) == 1
            page.reload()
            expect(card.get_by_role("button", name="重连")).to_be_visible()
            assert not call(b_local + "devices", headers=admin)[0]["online"]
            card.get_by_role("button", name="重连").click()
            expect(card.get_by_text("已连接", exact=True)).to_be_visible()
            session = page.evaluate(
                "origin => JSON.parse(localStorage.getItem('loch:pairing:' + origin))",
                b_origin)
            saved = json.loads((work / "host-b-pairings.json").read_text(encoding="utf-8"))
            assert saved[0]["TokenHash"] == hashlib.sha256(session["token"].encode("ascii")).hexdigest().upper()
            assert session["token"] not in (work / "host-b-pairings.json").read_text(encoding="utf-8")
            revoke = {"Origin": a_origin, "Authorization": "Bearer " + session["token"]}
            call(b_origin + "/device/v1/pair/status", method="POST", tls=tls, headers=revoke, expected=204)
            call(b_origin + "/device/v1/pair", method="DELETE", tls=tls,
                 headers={**revoke, "Origin": "https://192.168.200.20:8040"}, expected=403)
            call(b_origin + "/device/v1/pair", method="DELETE", tls=tls,
                 headers={**revoke, "Authorization": "Bearer invalid"}, expected=401)
            menu.click()
            card.get_by_role("button", name="移除配对").click()
            dialog = page.get_by_role("alertdialog")
            expect(dialog).to_be_visible()
            dialog.get_by_role("button", name="取消").click()
            expect(card.get_by_text("已连接", exact=True)).to_be_visible()
            menu.click()
            card.get_by_role("button", name="移除配对").click()
            dialog.get_by_role("button", name="移除配对").click()
            expect(card).to_have_count(0)
            expect(page.get_by_text("旧设备连接已移除。", exact=True)).to_be_visible()
            assert call(b_local + "devices", headers=admin) == []
            host_b.terminate()
            host_b.wait(timeout=10)
            host_b = start(stack, "host-b", b_port, b_api, b_origin)
            assert call(b_local + "devices", headers=admin) == []
            call(b_origin + "/device/v1/pair", method="DELETE", tls=tls, headers=revoke, expected=401)
            call(b_origin + "/device/v1/pair/status", method="POST", tls=tls, headers=revoke, expected=401)

            context.close()
            context = open_phone()
            page = context.pages[0]
            page.goto(a_origin + "/settings")
            card_a = page.locator(".connection-card").filter(has_text=a_origin)
            expect(card_a.get_by_text("已连接", exact=True)).to_be_visible()
            expect(card_a.get_by_role("slider", name="手机收听音量")).to_have_attribute("aria-valuenow", "400")
            page.wait_for_function("navigator.serviceWorker.controller !== null")
            host_a.terminate()
            host_a.wait(timeout=10)
            expect(card_a.get_by_role("button", name="重连")).to_be_visible()
            card_a.locator("summary").click()
            card_a.get_by_role("button", name="移除配对").click()
            page.get_by_role("alertdialog").get_by_role("button", name="移除配对").click()
            notice = "已在手机上移除配对。电脑可连接时会同步撤销。"
            expect(page.get_by_text(notice, exact=True)).to_be_visible()
            expect(card_a).to_have_count(0)
            context.close()
            context = open_phone()
            page = context.pages[0]
            page.goto(a_origin + "/settings")
            expect(page.get_by_text(notice, exact=True)).to_be_visible()
            host_a = start(stack, "host-a", a_port, a_api, a_origin)
            expect(page.get_by_text(notice, exact=True)).to_have_count(0, timeout=14000)
            assert {item["name"] for item in call(a_local + "devices", headers=admin)} == {"测试 Web B"}
            expect(sibling.get_by_text("已连接", exact=True)).to_be_visible(timeout=12000)
            print("PASS: browser restart, persisted offline removal, synchronized withdrawal, other pair unaffected", flush=True)
            context.close()
            sibling_browser.close()

    print("PASS: six-digit invitations, invalid attempt limit, 2x2 pairing, TLS, and origin restrictions")
    print(work)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--video", action="store_true")
    run(parser.parse_args().video)
