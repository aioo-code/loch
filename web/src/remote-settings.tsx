import { useEffect, useState, type ChangeEvent } from 'react';
import { Button } from '@astryxdesign/core/Button';
import { Card } from '@astryxdesign/core/Card';
import { TextInput } from '@astryxdesign/core/TextInput';
import { version } from '../package.json';
import type { ChannelConnection } from './channel-camera';

export type Appearance = 'system' | 'light' | 'dark';

export function useAppearance() {
  const [appearance, setAppearance] = useState<Appearance>(() => {
    try {
      const saved = localStorage.getItem('loch:appearance');
      if (saved === 'light' || saved === 'dark') return saved;
    } catch { }
    return 'system';
  });

  useEffect(() => {
    const system = window.matchMedia('(prefers-color-scheme: dark)');
    const color = document.querySelector('meta[name="theme-color"]');
    const sync = () => color?.setAttribute('content',
      appearance === 'dark' || (appearance === 'system' && system.matches) ? '#181818' : '#f5f5f5');
    sync();
    system.addEventListener('change', sync);
    try { localStorage.setItem('loch:appearance', appearance); } catch { }
    return () => system.removeEventListener('change', sync);
  }, [appearance]);

  return [appearance, setAppearance] as const;
}

export function useDeviceName() {
  const [name, setName] = useState(() => {
    try {
      return (sessionStorage.getItem('loch:channel-name') ??
        localStorage.getItem('loch:device-name') ?? '我的 Web 设备').slice(0, 48);
    } catch { return '我的 Web 设备'; }
  });
  useEffect(() => {
    try {
      sessionStorage.setItem('loch:channel-name', name);
      if (name.trim()) localStorage.setItem('loch:device-name', name.trim());
    } catch { }
  }, [name]);
  return [name, setName] as const;
}

export function RemoteSettings({ appearance, onAppearanceChange, name, onNameChange, connection,
  checkUpdate, checking, checkMessage }: {
  appearance: Appearance;
  onAppearanceChange: (mode: Appearance) => void;
  name: string;
  onNameChange: (name: string) => void;
  connection: ChannelConnection;
  checkUpdate: () => void;
  checking: boolean;
  checkMessage: string;
}) {
  function selectAppearance(event: ChangeEvent<HTMLSelectElement>) {
    const value = event.target.value;
    if (value === 'system' || value === 'light' || value === 'dark') onAppearanceChange(value);
  }

  return <Card>
    <section className="card-content remote-settings" aria-labelledby="settings-heading">
      <h2 id="settings-heading">设置</h2>
      {connection.sharing && <p className="remote-secondary">正在共享 · 频道 {connection.number}</p>}
      <div className="settings-group">
        <div className="remote-select">
          <label htmlFor="remote-appearance">外观</label>
          <select id="remote-appearance" value={appearance} onChange={selectAppearance}>
            <option value="system">跟随系统</option>
            <option value="light">浅色</option>
            <option value="dark">深色</option>
          </select>
        </div>
        <TextInput label="设备名称" value={name} width="100%" onChange={value => onNameChange(value.slice(0, 48))} />
        {connection.number && <p className="remote-secondary">设备名称在下次加入频道时生效。</p>}
      </div>
      <div className="settings-group">
        <div><h3>当前服务</h3><p className="remote-secondary">{location.host}</p></div>
        <div className="settings-version">
          <div><h3>版本</h3><p className="remote-secondary">{version}</p></div>
          <Button label={checking ? '正在检查…' : '检查更新'} onClick={checkUpdate} isDisabled={checking} />
        </div>
        {checkMessage && <p role="status" className="remote-secondary">{checkMessage}</p>}
      </div>
    </section>
  </Card>;
}
