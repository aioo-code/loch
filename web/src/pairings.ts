import { maxSoundVolume } from './audio';

export type Pair = {
  origin: string;
  token: string;
  computerName?: string;
  paused?: boolean;
  revoking?: boolean;
  soundVolume?: number;
};

export const pairingPrefix = 'loch:pairing:';
const legacyKey = 'lan-device-bridge-pairs';

export function privateOrigin(value: string): string {
  const url = new URL(value.trim());
  const parts = url.hostname.split('.').map(Number);
  const [first, second] = parts;
  const privateAddress = parts.length === 4 && parts.every(Number.isInteger) && (
    first === 10 || first === 127 ||
    (first === 192 && second === 168) ||
    (first === 172 && second >= 16 && second <= 31)
  );
  if (!privateAddress || url.protocol !== 'https:' || url.username || url.password ||
      url.pathname !== '/' || url.search || url.hash) {
    throw new Error('请输入电脑显示的局域网 HTTPS 地址。');
  }
  return url.origin;
}

function validate(pair: Pair): Pair | undefined {
  try {
    if (typeof pair.token === 'string' && /^[A-F0-9]{64}$/.test(pair.token) && privateOrigin(pair.origin) === pair.origin) {
      const volume = pair.soundVolume;
      return { origin: pair.origin, token: pair.token, paused: pair.paused === true, revoking: pair.revoking === true,
        computerName: typeof pair.computerName === 'string' ? pair.computerName.slice(0, 64) : undefined,
        soundVolume: typeof volume === 'number' && Number.isFinite(volume) && volume >= 0 && volume <= maxSoundVolume
          ? volume : undefined };
    }
  } catch {}
}

export function readPairing(value: string | null): Pair | undefined {
  try {
    return value ? validate(JSON.parse(value)) : undefined;
  } catch {
    return undefined;
  }
}

export function savePairing(pair: Pair) {
  localStorage.setItem(pairingPrefix + pair.origin, JSON.stringify(pair));
}

export function storedPairing(origin: string) {
  return readPairing(localStorage.getItem(pairingPrefix + origin));
}

export function deletePairing(pair: Pair) {
  if (storedPairing(pair.origin)?.token === pair.token) localStorage.removeItem(pairingPrefix + pair.origin);
}

export function restorePairings(): Pair[] {
  const result = new Map<string, Pair>();
  try {
    for (let index = 0; index < localStorage.length; index++) {
      const key = localStorage.key(index);
      if (!key?.startsWith(pairingPrefix)) continue;
      const pair = readPairing(localStorage.getItem(key));
      if (pair && key === pairingPrefix + pair.origin) result.set(pair.origin, pair);
    }
    const legacy = JSON.parse(sessionStorage.getItem(legacyKey) ?? '[]') as Pair[];
    if (Array.isArray(legacy)) {
      for (const value of legacy) {
        const pair = validate(value);
        if (!pair || result.has(pair.origin)) continue;
        savePairing(pair);
        result.set(pair.origin, pair);
      }
    }
    sessionStorage.removeItem(legacyKey);
  } catch {}
  return [...result.values()];
}
