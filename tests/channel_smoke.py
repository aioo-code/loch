import argparse
import contextlib
import os
import secrets
import socket
import ssl
import subprocess
import tempfile
import time
from pathlib import Path

from playwright.sync_api import expect, sync_playwright

from pairing_smoke import BUILD, EDGE, ROOT, browser_certificate_pin, call, decode_frame, reserved_ports, wait_for_host


def wait_until(predicate, failure, seconds=12):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if predicate():
            return
        time.sleep(0.1)
    raise AssertionError(failure)


def run(address):
    runtime = ROOT / ".runtime"
    runtime.mkdir(exist_ok=True)
    work = Path(tempfile.mkdtemp(prefix="channel-smoke-", dir=runtime))
    print(work, flush=True)
    a_lan, a_local, b_lan, b_local = reserved_ports(4)
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp:
        udp.bind((address, 0))
        discovery = udp.getsockname()[1]
    origin = f"https://{address}:{a_lan}"
    channel = "007"
    endpoint = f"{origin}/channel/v1/{channel}/devices"
    second_origin = f"https://{address}:{b_lan}"
    second_endpoint = f"{second_origin}/channel/v1/{channel}/devices"
    local = f"http://127.0.0.1:{a_local}/local/v1"
    env = {
        **os.environ,
        "BRIDGE_ADDRESS": address,
        "BRIDGE_CHANNEL_DISCOVERY_PORT": str(discovery),
        "BRIDGE_CERTIFICATE": str(work / "bridge.pfx"),
        "BRIDGE_CERTIFICATE_PASSWORD": secrets.token_hex(24),
        "BRIDGE_WEB_ROOT": str(ROOT / "web/dist"),
        "BRIDGE_LOCAL_TOKEN": secrets.token_hex(32),
        "BRIDGE_WEB_ORIGIN": origin,
    }
    reader = work / "reader"
    subprocess.run(["dotnet", "build", str(ROOT / "tests/ReadChannelVideo.cs"), "-o", str(reader), "-v", "quiet"],
                   check=True, timeout=90, creationflags=subprocess.CREATE_NO_WINDOW)
    subprocess.run(["dotnet", str(BUILD), "certificate", str(work)], env=env, check=True,
                   stdout=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW)
    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    tls.verify_flags |= ssl.VERIFY_X509_STRICT
    tls.load_verify_locations(cadata=ssl.DER_cert_to_PEM_cert((work / "bridge-root.cer").read_bytes()))
    local_auth = {"Authorization": "Bearer " + env["BRIDGE_LOCAL_TOKEN"]}

    def terminals():
        return call(local + "/terminals", headers=local_auth)

    def events():
        return call(local + "/connection-log", headers=local_auth)

    def launch(stack, args, overrides, label):
        log_path = work / f"{label}.log"
        log = stack.enter_context(log_path.open("wb"))
        process = subprocess.Popen(args, env={**env, **overrides}, stdout=log, stderr=subprocess.STDOUT,
                                   creationflags=subprocess.CREATE_NO_WINDOW)

        def close():
            if process.poll() is None:
                process.terminate()
            process.wait(timeout=10)

        stack.callback(close)
        return process, log_path

    with contextlib.ExitStack() as stack:
        a, a_log = launch(stack, ["dotnet", str(BUILD)], {
            "BRIDGE_LAN_PORT": str(a_lan), "BRIDGE_LOCAL_PORT": str(a_local),
            "BRIDGE_PAIRING_STORE": str(work / "a-pairings.json"),
        }, "host-a")
        b, b_log = launch(stack, ["dotnet", str(BUILD)], {
            "BRIDGE_LAN_PORT": str(b_lan), "BRIDGE_LOCAL_PORT": str(b_local),
            "BRIDGE_PAIRING_STORE": str(work / "b-pairings.json"),
        }, "host-b")
        wait_for_host(a, origin, tls, a_log)
        wait_for_host(b, f"https://{address}:{b_lan}", tls, b_log)
        for route in ("/terminals", "/connection-log"):
            call(local + route, expected=401)
            call(origin + "/local/v1" + route, tls=tls, expected=404)

        known = {event["connection"] for event in events()}
        with socket.create_connection((address, a_lan), timeout=3):
            pass
        wait_until(lambda: any(event["event"] == "tls-incomplete" and event["connection"] not in known
                               for event in events()), "Pre-HTTPS disconnect was not logged.")
        unfinished = next(event["connection"] for event in events()
                          if event["event"] == "tls-incomplete" and event["connection"] not in known)
        wait_until(lambda: {event["event"] for event in events() if event["connection"] == unfinished}
                   == {"tcp-open", "tls-incomplete", "tcp-closed"}, "Unexpected pre-HTTPS connection events.")

        call(origin + "/join?test=private-query-marker", tls=tls)
        page_request = next(event for event in events() if event["event"] == "http" and event["path"] == "/join")
        assert page_request["status"] == 200
        assert {"tcp-open", "tls-ready"} <= {event["event"] for event in events()
                                             if event["connection"] == page_request["connection"]}

        def discover():
            found = subprocess.check_output(["dotnet", str(reader / "ReadChannelVideo.dll"), "--list"],
                env=env, text=True, timeout=8, creationflags=subprocess.CREATE_NO_WINDOW)
            return {int(port): identity for port, identity in map(str.split, found.splitlines())}

        identities = discover()
        assert set(identities) == {a_lan, b_lan} and identities[a_lan] != identities[b_lan], identities

        with sync_playwright() as playwright:
            browser = playwright.chromium.launch(executable_path=str(EDGE), headless=True,
                args=["--ignore-certificate-errors-spki-list=" + browser_certificate_pin(a_lan, address)])
            context = browser.new_context(viewport={"width": 390, "height": 820}, user_agent="Loch test EdgiOS/1")
            context.add_init_script("""
                window.lochRequestedLenses = [];
                navigator.mediaDevices.getUserMedia = async ({ video, audio }) => {
                  if (!video || audio) throw new Error('Expected camera only');
                  window.lochRequestedLenses.push(video.facingMode.ideal);
                  const canvas = document.createElement('canvas');
                  canvas.width = 320; canvas.height = 240;
                  const context = canvas.getContext('2d');
                  let x = 0;
                  function draw() {
                    context.fillStyle = '#444'; context.fillRect(0, 0, 320, 240);
                    context.fillStyle = '#eee'; context.fillRect(x++ % 256, 60, 64, 120);
                  }
                  draw();
                  const timer = setInterval(draw, 50);
                  const stream = canvas.captureStream(20);
                  const track = stream.getVideoTracks()[0];
                  const stop = track.stop.bind(track);
                  track.stop = () => { clearInterval(timer); stop(); };
                  return stream;
                };
            """)
            page = context.new_page()
            assert b"/app.js" in call(origin + "/join", tls=tls)
            page.goto(origin + "/channel")
            expect(page).to_have_url(origin + "/join")
            expect(page.get_by_role("heading", name="加入频道")).to_be_visible()
            wait_until(lambda: len(terminals()) == 1, "Opening the page did not register a browser.")
            [browser_terminal] = terminals()
            terminal_id = browser_terminal["id"]
            assert browser_terminal["kind"] == "browser" and browser_terminal["browser"] == "Loch test EdgiOS/1"
            assert page.get_by_role("heading", name="配对电脑").count() == 0
            expect(page.get_by_role("button", name="配对兼容")).to_have_count(0)
            page.get_by_role("textbox", name="频道号", exact=True).fill(channel)
            page.get_by_role("textbox", name="频道内设备名称").fill("现场摄像头")
            page.get_by_role("button", name="加入频道", exact=True).click()
            expect(page.get_by_role("heading", name=f"频道 {channel}")).to_be_visible()
            expect(page).to_have_url(origin + "/channel")
            device = call(endpoint, tls=tls)[0]
            assert device["name"] == "现场摄像头" and not device["videoActive"]
            assert next(item for item in terminals() if item["id"] == terminal_id)["name"] == "现场摄像头"
            assert any(event["event"] == "channel-joined" and event["channel"] == channel and
                       event["terminalId"] == terminal_id for event in events())
            assert call(f"{origin}/channel/v1/008/devices", tls=tls) == []
            assert call(f"{origin}/channel/v1/7/devices", tls=tls) == []
            call(endpoint, headers={"Origin": "https://192.168.200.10"}, tls=tls, expected=404)
            call(f"{origin}/channel/v1/008/devices/{device['id']}/video", tls=tls, expected=404)
            assert call(f"http://127.0.0.1:{a_local}/local/v1/devices", headers={
                "Authorization": "Bearer " + env["BRIDGE_LOCAL_TOKEN"],
            }) == []

            page.get_by_role("button", name="开始共享").click()
            expect(page.get_by_role("heading", name="正在共享", exact=True)).to_be_visible(timeout=20000)
            page.wait_for_function("document.querySelector('.remote-camera video')?.videoWidth > 0")
            assert call(endpoint, tls=tls)[0]["videoActive"]
            assert page.get_by_role("heading", name="配对电脑").count() == 0
            page.get_by_role("button", name="放大", exact=True).click()
            expanded = page.get_by_role("dialog", name="本机预览")
            expect(expanded).to_be_visible()
            expanded.get_by_role("button", name="收起画面").click()
            expect(expanded).not_to_be_visible()
            page.get_by_role("button", name="切换镜头").click()
            expect(page.get_by_text("前置镜头", exact=True)).to_be_visible()
            expect(page.get_by_role("heading", name="正在共享", exact=True)).to_be_visible(timeout=20000)
            assert page.evaluate("window.lochRequestedLenses") == ["environment", "user"]

            page.get_by_role("button", name="设置", exact=True).click()
            expect(page).to_have_url(origin + "/settings")
            expect(page.get_by_text(f"正在共享 · 频道 {channel}")).to_be_visible()
            assert call(endpoint, tls=tls)[0]["videoActive"]
            page.get_by_label("外观", exact=True).select_option("dark")
            expect(page.locator("html")).to_have_attribute("data-theme", "dark")
            page.screenshot(path=str(work / "settings-dark-390.png"), animations="disabled")
            page.get_by_role("button", name="返回现场", exact=True).click()
            expect(page).to_have_url(origin + "/channel")
            expect(page.get_by_role("button", name="停止共享")).to_be_visible()
            for width, height, columns in ((320, 740, 1), (390, 820, 1), (768, 960, 2), (1280, 800, 2), (844, 390, 2)):
                page.set_viewport_size({"width": width, "height": height})
                grid = page.locator(".remote-field").evaluate("element => getComputedStyle(element).gridTemplateColumns")
                assert len(grid.split()) == columns and page.evaluate("document.documentElement.scrollWidth <= innerWidth")
                page.screenshot(path=str(work / f"sharing-dark-{width}x{height}.png"), animations="disabled")
            page.set_viewport_size({"width": 390, "height": 820})
            page.get_by_role("button", name="设置", exact=True).click()
            page.get_by_label("外观", exact=True).select_option("light")
            expect(page.locator("html")).to_have_attribute("data-theme", "light")
            page.go_back()
            expect(page).to_have_url(origin + "/channel")
            page.screenshot(path=str(work / "sharing-390.png"))

            probes = []
            for index in range(2):
                output = work / f"viewer-{index}.h264"
                process, logfile = launch(stack, [
                    "dotnet", str(reader / "ReadChannelVideo.dll"), str(a_lan), channel, device["id"], str(output)
                ], {}, f"viewer-{index}")
                probes.append((process, logfile, output))
            for process, logfile, output in probes:
                wait_until(lambda: output.exists() or process.poll() is not None, "Viewer did not attach.")
                assert process.poll() is None and output.exists(), logfile.read_text(encoding="utf-8", errors="replace")
                decode_frame(page, output.read_bytes())
            assert sum(item["kind"] == "desktop" for item in terminals()) == 2

            second = context.new_page()
            second.goto(second_origin + "/join")
            second.get_by_role("textbox", name="频道号", exact=True).fill(channel)
            second.get_by_role("textbox", name="频道内设备名称").fill("第二台摄像头")
            second.get_by_role("button", name="加入频道", exact=True).click()
            second.get_by_role("button", name="开始共享").click()
            expect(second.get_by_role("heading", name="正在共享", exact=True)).to_be_visible(timeout=20000)
            second_id = call(second_endpoint, tls=tls)[0]["id"]
            second_output = work / "second-camera.h264"
            other_reader, other_log = launch(stack, [
                "dotnet", str(reader / "ReadChannelVideo.dll"), str(b_lan), channel, second_id, str(second_output),
            ], {}, "other-camera")
            wait_until(lambda: second_output.exists() or other_reader.poll() is not None, "Second camera was not found.")
            assert other_reader.poll() is None and second_output.exists(), other_log.read_text(encoding="utf-8", errors="replace")
            decode_frame(second, second_output.read_bytes())

            page.get_by_role("button", name="停止共享").click()
            for process, logfile, _ in probes:
                assert process.wait(timeout=8) == 0, logfile.read_text(encoding="utf-8", errors="replace")
            wait_until(lambda: not call(endpoint, tls=tls)[0]["videoActive"], "Video remained shared.")
            assert other_reader.poll() is None and call(second_endpoint, tls=tls)[0]["videoActive"]
            second.get_by_role("button", name="离开频道").click()
            second.get_by_role("alertdialog").get_by_role("button", name="离开频道").click()
            assert other_reader.wait(timeout=8) == 0, other_log.read_text(encoding="utf-8", errors="replace")
            page.get_by_role("button", name="离开频道").click()
            expect(page).to_have_url(origin + "/join")
            wait_until(lambda: call(endpoint, tls=tls) == [], "Membership survived leaving.")
            wait_until(lambda: any(event["event"] == "channel-left" and event["channel"] == channel and
                                   event["terminalId"] == terminal_id for event in events()),
                       "Leaving the channel did not log the terminal.")
            page.get_by_role("button", name="加入频道", exact=True).click()
            expect(page.get_by_role("heading", name=f"频道 {channel}")).to_be_visible()
            assert not call(endpoint, tls=tls)[0]["videoActive"]
            assert [item["id"] for item in terminals() if item["kind"] == "browser"] == [terminal_id]
            token = page.evaluate("localStorage.getItem('loch:terminal')")
            browser.close()

        a.terminate()
        a.wait(timeout=10)
        assert discover() == {b_lan: identities[b_lan]}
        restored, restored_log = launch(stack, ["dotnet", str(BUILD)], {
            "BRIDGE_LAN_PORT": str(a_lan), "BRIDGE_LOCAL_PORT": str(a_local),
            "BRIDGE_PAIRING_STORE": str(work / "a-pairings.json"),
        }, "host-a-restored")
        wait_for_host(restored, origin, tls, restored_log)
        assert discover() == identities
        assert [item["id"] for item in terminals() if item["kind"] == "browser"] == [terminal_id]
        assert any(event["event"] == "channel-left" and event["terminalId"] == terminal_id for event in events())
        history = (work / "Logs" / "a-pairings-connections.jsonl").read_text(encoding="utf-8")
        assert "private-query-marker" not in history and token not in history
        assert token not in (work / "a-pairings-terminals.json").read_text(encoding="utf-8")

    print("PASS: service isolation, two viewers, video decoding, persisted terminals and connection events")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--address", required=True, help="IPv4 address of the local LAN interface under test")
    run(parser.parse_args().address)
