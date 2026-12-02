import argparse
import contextlib
import json
import os
import queue
import secrets
import ssl
import subprocess
import tempfile
import threading
import time
from pathlib import Path

from playwright.sync_api import expect, sync_playwright

from channel_smoke import wait_until
from pairing_smoke import BUILD, EDGE, ROOT, browser_certificate_pin, call, decode_frame, reserved_ports, wait_for_host


def run(address):
    runtime = ROOT / ".runtime"
    runtime.mkdir(exist_ok=True)
    work = Path(tempfile.mkdtemp(prefix="channel-call-smoke-", dir=runtime))
    print(work, flush=True)
    lan, local, discovery = reserved_ports(3)
    origin = f"https://{address}:{lan}"
    number = "1111"
    endpoint = f"{origin}/channel/v1/{number}/devices"
    env = {
        **os.environ,
        "BRIDGE_ADDRESS": address,
        "BRIDGE_LAN_PORT": str(lan),
        "BRIDGE_LOCAL_PORT": str(local),
        "BRIDGE_CHANNEL_DISCOVERY_PORT": str(discovery),
        "BRIDGE_CERTIFICATE": str(work / "bridge.pfx"),
        "BRIDGE_CERTIFICATE_PASSWORD": secrets.token_hex(24),
        "BRIDGE_WEB_ROOT": str(ROOT / "web/dist"),
        "BRIDGE_LOCAL_TOKEN": secrets.token_hex(32),
        "BRIDGE_WEB_ORIGIN": origin,
        "BRIDGE_PAIRING_STORE": str(work / "pairings.json"),
    }
    for name in ("ChannelCallProbe", "ReadChannelVideo"):
        subprocess.run(["dotnet", "build", str(ROOT / f"tests/{name}.cs"), "-o", str(work / name), "-v", "quiet"],
                       check=True, timeout=90, creationflags=subprocess.CREATE_NO_WINDOW)
    subprocess.run(["dotnet", str(BUILD), "certificate", str(work)], env=env, check=True,
                   stdout=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW)
    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    tls.verify_flags |= ssl.VERIFY_X509_STRICT
    tls.load_verify_locations(cadata=ssl.DER_cert_to_PEM_cert((work / "bridge-root.cer").read_bytes()))

    with contextlib.ExitStack() as stack:
        def launch(args, label, interactive=False):
            logfile = work / f"{label}.log"
            log = stack.enter_context(logfile.open("wb"))
            process = subprocess.Popen(["dotnet", *args], env=env, stderr=log,
                stdout=subprocess.PIPE if interactive else log, stdin=subprocess.PIPE if interactive else None,
                encoding="utf-8" if interactive else None, creationflags=subprocess.CREATE_NO_WINDOW)

            def stop():
                if process.poll() is None:
                    process.terminate()
                process.wait(timeout=10)
                if interactive:
                    process.stdin.close()
                    process.stdout.close()

            stack.callback(stop)
            return process, logfile

        host, host_log = launch([str(BUILD)], "host")
        wait_for_host(host, origin, tls, host_log)
        desk, desk_log = launch([str(work / "ChannelCallProbe/ChannelCallProbe.dll"), str(lan), number], "desktop", True)
        events = queue.Queue()

        def collect_events():
            for line in desk.stdout:
                events.put(json.loads(line))

        threading.Thread(target=collect_events, daemon=True).start()

        def receive(kind):
            deadline = time.monotonic() + 12
            while (time_left := deadline - time.monotonic()) > 0:
                try:
                    event = events.get(timeout=time_left)
                except queue.Empty:
                    break
                if event["type"] == kind:
                    return event
            raise AssertionError(f"Expected {kind}. {desk_log.read_text(encoding='utf-8', errors='replace')}")

        def command(action, key):
            desk.stdin.write(f"{action} {key}\n")
            desk.stdin.flush()

        receive("ready")
        with sync_playwright() as playwright:
            browser = playwright.chromium.launch(executable_path=str(EDGE), headless=True, args=[
                "--use-fake-device-for-media-stream", "--use-fake-ui-for-media-stream",
                "--ignore-certificate-errors-spki-list=" + browser_certificate_pin(lan, address)])
            context = browser.new_context(permissions=["microphone", "camera"])
            context.add_init_script("""
                const capture = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
                navigator.mediaDevices.getUserMedia = async constraints => {
                  if (!constraints.video) return capture(constraints);
                  const canvas = document.createElement('canvas');
                  canvas.width = 320;
                  canvas.height = 240;
                  const painter = canvas.getContext('2d');
                  let step = 0;
                  function draw() {
                    painter.fillStyle = '#444'; painter.fillRect(0, 0, 320, 240);
                    painter.fillStyle = '#eee'; painter.fillRect(step++ % 256, 60, 64, 120);
                  }
                  draw();
                  const timer = setInterval(draw, 50);
                  const stream = canvas.captureStream(20);
                  const track = stream.getVideoTracks()[0];
                  const stop = track.stop.bind(track);
                  track.stop = () => { clearInterval(timer); stop(); };
                  return stream;
                };
                window.callPlaybackPackets = 0;
                const NodeClass = AudioWorkletNode;
                window.AudioWorkletNode = class extends NodeClass {
                  constructor(context, name, options) {
                    super(context, name, options);
                    if (!options?.processorOptions?.mono) return;
                    const post = this.port.postMessage.bind(this.port);
                    this.port.postMessage = (packet, transfer) => {
                      if (new Int16Array(packet)[0] === 4369) window.callPlaybackPackets++;
                      post(packet, transfer);
                    };
                  }
                };
            """)

            first_packets = []

            def phone(name, channel=number, share=False, audio_frames=None):
                page = context.new_page()
                if audio_frames is not None:
                    def record(socket):
                        if socket.url.endswith("/device/v1/call"):
                            socket.on("framereceived", lambda frame: audio_frames.append(frame)
                                      if isinstance(frame, bytes) else None)

                    page.on("websocket", record)
                page.goto(origin + "/join")
                page.get_by_role("textbox", name="频道号", exact=True).fill(channel)
                page.get_by_role("textbox", name="频道内设备名称").fill(name)
                page.get_by_role("button", name="加入频道", exact=True).click()
                if share:
                    page.get_by_role("button", name="开始共享").click()
                    expect(page.get_by_role("heading", name="正在共享", exact=True)).to_be_visible(timeout=20000)
                return page

            first = phone("机柜 iPhone", share=True, audio_frames=first_packets)
            second = phone("工作台手机", share=True)
            third = phone("巡检手机")
            other = phone("别的频道", channel="1112")
            expect(other.get_by_role("button", name="呼叫管理台")).to_be_disabled()
            devices = {item["name"]: item for item in call(endpoint, tls=tls)}
            assert not devices["巡检手机"]["videoActive"]
            command("dial", devices["机柜 iPhone"]["id"])
            initial = receive("ringing")
            expect(first.get_by_role("button", name="接听", exact=True)).to_be_visible()
            expect(second.get_by_role("button", name="接听", exact=True)).to_have_count(0)
            # Media sent before consent is discarded.
            command("audio", initial["id"])
            command("end", initial["id"])
            assert receive("ended")["reason"] == "cancelled"
            expect(first.get_by_role("button", name="接听", exact=True)).to_have_count(0)
            assert not first_packets

            command("dial", devices["机柜 iPhone"]["id"])
            initial = receive("ringing")
            first.get_by_role("button", name="接听", exact=True).click()
            active = receive("active")
            assert active["id"] == initial["id"]
            assert receive("audio")["id"] == active["id"]
            assert not first_packets
            assert first.evaluate("window.callPlaybackPackets") == 0
            command("audio", active["id"])
            first.wait_for_function("window.callPlaybackPackets >= 3")
            first.get_by_role("button", name="设置", exact=True).click()
            expect(first).to_have_url(origin + "/settings")
            expect(first.get_by_role("button", name="挂断")).to_be_visible()
            before = first.evaluate("window.callPlaybackPackets")
            command("audio", active["id"])
            first.wait_for_function("count => window.callPlaybackPackets > count", arg=before)
            first.get_by_role("button", name="返回现场", exact=True).click()
            expect(first).to_have_url(origin + "/channel")

            def view(name, label):
                target = work / f"{label}.h264"
                process, logfile = launch([str(work / "ReadChannelVideo/ReadChannelVideo.dll"), str(lan),
                    number, devices[name]["id"], str(target)], label)
                wait_until(lambda: target.exists() or process.poll() is not None, "No frame for " + name)
                assert process.poll() is None and target.exists(), logfile.read_text(encoding="utf-8", errors="replace")
                decode_frame(first, target.read_bytes())
                return process

            original = view("机柜 iPhone", "before-switch")
            original.terminate()
            original.wait(timeout=5)
            changed = view("工作台手机", "after-switch")
            expect(first.get_by_text("联测管理台 · 通话中", exact=True)).to_be_visible()
            before = first.evaluate("window.callPlaybackPackets")
            command("audio", active["id"])
            first.wait_for_function("count => window.callPlaybackPackets > count", arg=before)
            command("end", active["id"])
            assert receive("ended")["reason"] == "hangup"
            expect(first.get_by_role("button", name="挂断")).to_have_count(0)
            assert changed.poll() is None
            view("工作台手机", "after-hangup")

            # A phone that has never shared video can initiate another call.
            third.get_by_role("button", name="呼叫管理台").click()
            incoming = receive("incoming")
            assert incoming["name"] == "巡检手机"
            command("accept", incoming["id"])
            assert receive("active")["id"] == incoming["id"]
            assert receive("audio")["id"] == incoming["id"]
            third.get_by_role("button", name="挂断").click()
            assert receive("ended")["reason"] == "hangup"
            assert changed.poll() is None
            browser.close()

    print("PASS: both call directions, PCM both ways, channel isolation, preview switch and video after hangup")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--address", required=True)
    run(parser.parse_args().address)
