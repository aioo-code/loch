import argparse
import hashlib
import os
import re
import secrets
import shutil
import ssl
import subprocess
import tempfile
from pathlib import Path

from playwright.sync_api import expect, sync_playwright

from pairing_smoke import BUILD, EDGE, ROOT, browser_certificate_pin, reserved_ports, wait_for_host


def run(address):
    runtime = ROOT / ".runtime"
    runtime.mkdir(exist_ok=True)
    work = Path(tempfile.mkdtemp(prefix="pwa-update-smoke-", dir=runtime))
    web = work / "web"
    web.mkdir()
    print(work, flush=True)
    lan, local = reserved_ports(2)
    origin = f"https://{address}:{lan}"
    env = {
        **os.environ,
        "BRIDGE_ADDRESS": address,
        "BRIDGE_LAN_PORT": str(lan),
        "BRIDGE_LOCAL_PORT": str(local),
        "BRIDGE_CHANNEL_DISCOVERY_PORT": str(reserved_ports(1)[0]),
        "BRIDGE_CERTIFICATE": str(work / "bridge.pfx"),
        "BRIDGE_CERTIFICATE_PASSWORD": secrets.token_hex(24),
        "BRIDGE_WEB_ROOT": str(web),
        "BRIDGE_LOCAL_TOKEN": secrets.token_hex(32),
        "BRIDGE_WEB_ORIGIN": origin,
        "BRIDGE_PAIRING_STORE": str(work / "pairings.json"),
    }
    subprocess.run(["dotnet", str(BUILD), "certificate", str(work)], env=env, check=True,
                   stdout=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW)
    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    tls.load_verify_locations(cadata=ssl.DER_cert_to_PEM_cert((work / "bridge-root.cer").read_bytes()))

    (web / "index.html").write_text('''
        <html lang="zh-CN"><meta charset="utf-8"><h1>旧版 Loch</h1>
        <script src="/app.js"></script>
        <script>navigator.serviceWorker.register('/sw.js')</script></html>
    ''', encoding="utf-8")
    (web / "app.js").write_text("window.legacyLoch = true;", encoding="utf-8")
    (web / "sw.js").write_text('''
        const cache = 'lan-device-bridge-test-legacy';
        self.addEventListener('install', event =>
          event.waitUntil(caches.open(cache).then(store => store.add('/app.js')).then(() => self.skipWaiting())));
        self.addEventListener('activate', event => event.waitUntil(self.clients.claim()));
        self.addEventListener('fetch', event => {
          if (new URL(event.request.url).pathname === '/app.js')
            event.respondWith(caches.open(cache).then(store => store.match('/app.js')));
        });
    ''', encoding="utf-8")

    def join(page, number, name):
        page.get_by_role("textbox", name="频道号", exact=True).fill(number)
        page.get_by_role("textbox", name="频道内设备名称").fill(name)
        page.get_by_role("button", name="加入频道", exact=True).click()
        expect(page.get_by_role("heading", name=f"频道 {number}")).to_be_visible()

    log_path = work / "host.log"
    with log_path.open("wb") as log, subprocess.Popen(["dotnet", str(BUILD)], env=env, stdout=log,
            stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW) as host:
        try:
            wait_for_host(host, origin, tls, log_path)
            with sync_playwright() as playwright:
                browser = playwright.chromium.launch(executable_path=str(EDGE), headless=True,
                    args=["--ignore-certificate-errors-spki-list=" + browser_certificate_pin(lan, address)])
                context = browser.new_context(viewport={"width": 320, "height": 740})
                page = context.new_page()
                page.goto(origin + "/join")
                expect(page.get_by_role("heading", name="旧版 Loch")).to_be_visible()
                page.wait_for_function("navigator.serviceWorker.controller && window.legacyLoch")

                shutil.copytree(ROOT / "web/dist", web, dirs_exist_ok=True)
                page.reload()
                expect(page.get_by_role("button", name="刷新", exact=True)).to_be_visible()
                update = page.get_by_role("button", name="更新并刷新", exact=True)
                expect(update).to_be_visible(timeout=15000)
                with page.expect_navigation():
                    update.click()
                expect(page.get_by_role("heading", name="加入频道", exact=True)).to_be_visible()
                assert not page.evaluate("window.legacyLoch")
                page.get_by_role("button", name="设置", exact=True).click()
                page.get_by_label("外观", exact=True).select_option("dark")
                expect(page.locator("html")).to_have_attribute("data-theme", "dark")
                page.get_by_role("button", name="返回加入页", exact=True).click()
                expect(page).to_have_url(origin + "/join")

                second = context.new_page()
                second.goto(origin + "/join")
                join(page, "013", "现场手机")
                join(second, "013", "第二标签页")
                js = web / "pwa/app.js"
                with js.open("a", encoding="utf-8") as stream:
                    stream.write("\n;window.lochUpdateTestVersion = 2;\n")
                worker = web / "sw.js"
                new_hash = hashlib.sha256(js.read_bytes()).hexdigest()
                updated, count = re.subn(r"(?<=const cacheName = prefix \+ ')[a-f0-9]{64}", new_hash,
                                         worker.read_text(encoding="utf-8"))
                assert count == 1
                worker.write_text(updated, encoding="utf-8")
                page.bring_to_front()
                page.get_by_role("button", name="设置", exact=True).click()
                expect(page).to_have_url(origin + "/settings")
                page.get_by_role("button", name="检查更新", exact=True).click()
                expect(update).to_be_visible(timeout=15000)
                page.get_by_role("button", name="返回现场", exact=True).click()
                expect(page).to_have_url(origin + "/channel")
                expect(page.get_by_role("heading", name="频道 013")).to_be_visible()
                assert page.evaluate("window.lochUpdateTestVersion") is None
                assert page.evaluate("Boolean(navigator.serviceWorker.controller)")
                page.screenshot(path=str(work / "update-320.png"))

                update.click()
                dialog = page.get_by_role("alertdialog")
                expect(dialog).to_be_visible()
                dialog.get_by_role("button", name="取消", exact=True).click()
                expect(page.get_by_role("heading", name="频道 013")).to_be_visible()
                update.click()
                with page.expect_navigation():
                    dialog.get_by_role("button", name="更新并刷新", exact=True).click()
                expect(page.get_by_role("textbox", name="频道号", exact=True)).to_have_value("013")
                expect(page.get_by_role("textbox", name="频道内设备名称")).to_have_value("现场手机")
                expect(page).to_have_url(origin + "/join")
                expect(page.locator("html")).to_have_attribute("data-theme", "dark")
                assert page.evaluate("window.lochUpdateTestVersion") == 2
                expect(second.get_by_role("heading", name="频道 013")).to_be_visible()
                expect(second.get_by_role("button", name="更新并刷新", exact=True)).to_be_visible()
                assert second.evaluate("window.lochUpdateTestVersion") is None

                context.set_offline(True)
                with page.expect_navigation():
                    page.get_by_role("button", name="刷新", exact=True).click()
                expect(page.get_by_role("textbox", name="频道号", exact=True)).to_have_value("013")
                assert page.evaluate("window.lochUpdateTestVersion") == 2
                browser.close()
        finally:
            host.terminate()
            host.wait(timeout=10)

    print("PASS: legacy cache, update notification, channel confirmation, other tab, offline refresh")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--address", required=True)
    run(parser.parse_args().address)
