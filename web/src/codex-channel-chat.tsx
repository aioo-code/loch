import { useEffect, useLayoutEffect, useRef, useState, type FormEvent } from 'react';
import { Button } from '@astryxdesign/core/Button';
import { Card } from '@astryxdesign/core/Card';
import { terminalToken } from './terminal';

const api = '/device/v1/chat';
type Session = { id: string; name: string };
type Delivery = { session: string; name: string; status: string; reply?: string; error?: string };
type Message = { id: string; sender: string; name: string; text: string; photoType?: string; at: string;
  deliveries: Delivery[]; attachments?: { name: string }[] };
type AttachmentPolicy = { extensions: string[]; maxFiles: number; maxFileBytes: number; maxTotalBytes: number };
type View = { number: string; member: string; sessions: Session[]; messages: Message[]; previous: string[];
  attachmentPolicy?: AttachmentPolicy; members?: { name: string }[] };
type Room = { number: string };
const legacyPhotoPolicy: AttachmentPolicy = {
  extensions: ['.jpg', '.jpeg', '.png', '.webp'], maxFiles: 1, maxFileBytes: 12 * 1024 * 1024, maxTotalBytes: 12 * 1024 * 1024,
};

const states: Record<string, string> = {
  queued: '排队中', sending: '发送中', running: 'Codex 正在处理', approval: '等待 Windows 确认',
  completed: '已完成', undelivered: '未送达', failed: '处理失败', uncertain: '送达待确认',
};

async function chatFetch(url: string, init?: RequestInit): Promise<Response> {
  const token = terminalToken();
  if (!token) throw new Error('手机需要通过 Loch 的 HTTPS 地址进入。');
  const headers = new Headers(init?.headers);
  headers.set('Authorization', 'Bearer ' + token);
  const response = await fetch(api + url, { ...init, headers, cache: 'no-store' });
  if (!response.ok) {
    const body = await response.json().catch(() => null);
    throw new Error(body?.error || (response.status === 404 ? '这个 Loch 服务尚未启用频道消息。' : '无法连接频道。'));
  }
  return response;
}

async function request<T>(url: string, init?: RequestInit): Promise<T> {
  const response = await chatFetch(url, init);
  return response.status === 204 ? undefined as T : await response.json() as T;
}

function LegacyPhoto({ path, type, onLoad }: { path: string; type: string; onLoad?: () => void }) {
  const [url, setUrl] = useState<string>();
  useEffect(() => {
    const token = terminalToken();
    if (!token) return;
    const cancel = new AbortController();
    let source: string | undefined;
    void fetch(api + path, { headers: { Authorization: 'Bearer ' + token }, signal: cancel.signal })
      .then(response => response.ok ? response.blob() : Promise.reject())
      .then(blob => {
        if (!cancel.signal.aborted) setUrl(source = URL.createObjectURL(blob));
      }).catch(() => {});
    return () => { cancel.abort(); if (source) URL.revokeObjectURL(source); };
  }, [path]);
  const extension = type === 'image/png' ? 'png' : type === 'image/webp' ? 'webp' : 'jpg';
  return url ? <a href={url} download={'原始照片.' + extension} aria-label="打开原始照片">
    <img src={url} alt="消息照片" onLoad={onLoad} />
  </a> : null;
}

function downloadFile(blob: Blob, name: string) {
  const url = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = name;
  link.click();
  window.setTimeout(() => URL.revokeObjectURL(url), 60000);
}

function fileKey(file: File) {
  return JSON.stringify([file.name, file.size, file.lastModified]);
}

function layoutDesktopInput(measure: HTMLSpanElement) {
  const multiline = measure.textContent?.includes('\n') || measure.scrollWidth > measure.clientWidth;
  measure.parentElement?.toggleAttribute('data-multiline', multiline);
}

export function CodexChannelChat({ name, preferred, onRoomChange, onRosterChange, embedded = false }: {
  name: string; preferred?: string; onRoomChange?: (room: string) => void; embedded?: boolean;
  onRosterChange?: (room: string, people: string[], sessions: string[]) => void;
}) {
  const [rooms, setRooms] = useState<Room[]>();
  const [number, setNumber] = useState('');
  const [view, setView] = useState<View>();
  const [text, setText] = useState('');
  const [attachments, setAttachments] = useState<File[]>([]);
  const [target, setTarget] = useState('last');
  const [sending, setSending] = useState(false);
  const [error, setError] = useState('');
  const [connectionError, setConnectionError] = useState('');
  const file = useRef<HTMLInputElement>(null);
  const draftMeasure = useRef<HTMLSpanElement>(null);
  const messages = useRef<HTMLOListElement>(null);
  const followMessages = useRef(true);
  const draftId = useRef('');
  const opened = useRef(false);

  useEffect(() => {
    if (opened.current) return;
    opened.current = true;
    const invite = new URLSearchParams(location.hash.slice(1)).get('invite');
    void (async () => {
      try {
        const joined = invite ? await request<Room>('/invites/redeem', {
          method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ invite, name }),
        }) : undefined;
        const available = await request<Room[]>('/channels');
        if (joined) history.replaceState(history.state, '', location.pathname + location.search);
        setRooms(available);
        setNumber(joined?.number ?? available.find(room => room.number === preferred)?.number ?? available[0]?.number ?? '');
      } catch (problem) {
        setError(String((problem as Error).message));
        setRooms([]);
      }
    })();
  }, [name, preferred]);

  useEffect(() => { if (number) onRoomChange?.(number); }, [number, onRoomChange]);

  useEffect(() => {
    setView(undefined);
    followMessages.current = true;
    setTarget('last');
    setText('');
    setAttachments([]);
    draftId.current = '';
    if (!number) return;
    let disposed = false;
    let timer: number;
    let announcedRoster = '';
    async function update() {
      try {
        const next = await request<View>(`/channels/${number}/messages`);
        if (disposed) return;
        setView(next);
        setConnectionError('');
        if (onRosterChange) {
          const people = next.members?.map(member => member.name) ?? [];
          const sessions = next.sessions.map(session => session.name);
          const roster = JSON.stringify([people, sessions]);
          if (roster !== announcedRoster) {
            announcedRoster = roster;
            onRosterChange(next.number, people, sessions);
          }
        }
      } catch (problem) {
        if (!disposed) setConnectionError(String((problem as Error).message));
      } finally {
        if (!disposed) timer = window.setTimeout(update, 900);
      }
    }
    void update();
    return () => { disposed = true; window.clearTimeout(timer); };
  }, [number, onRosterChange]);

  function scrollToLatest() {
    if (embedded && followMessages.current && messages.current)
      messages.current.scrollTop = messages.current.scrollHeight;
  }

  useLayoutEffect(() => {
    const measure = draftMeasure.current;
    if (!measure) return;
    const observer = new ResizeObserver(() => {
      layoutDesktopInput(measure);
      scrollToLatest();
    });
    observer.observe(measure);
    return () => observer.disconnect();
  }, [embedded, view?.number]);

  useLayoutEffect(() => {
    if (draftMeasure.current) layoutDesktopInput(draftMeasure.current);
    scrollToLatest();
  }, [embedded, view, text, attachments]);

  const previous = view?.previous.map(id => view.sessions.find(session => session.id === id)?.name) ?? [];
  const canReuse = previous.length > 0 && previous.every(Boolean);
  const recipient = view?.sessions.length === 0 && view.previous.length === 0 && target === 'last' ? 'channel' : target;
  const destinations = recipient === 'channel' || (recipient === 'last' ? canReuse || view?.sessions.length === 1 :
    recipient === 'all' ? (view?.sessions.length ?? 0) > 1 : view?.sessions.some(session => session.id === recipient));
  const policy = view?.attachmentPolicy ?? legacyPhotoPolicy;

  function addFiles(input: HTMLInputElement) {
    const selected = Array.from(input.files ?? []);
    input.value = '';
    if (selected.length === 0) return;
    const current = view?.attachmentPolicy ? attachments : [];
    const next = [...new Map([...current, ...selected].map(item => [fileKey(item), item])).values()];
    if (next.some(item => item.name.length > 128 || !policy.extensions.some(ext => item.name.toLowerCase().endsWith(ext)))) {
      setError('请选择支持的文件，文件名最多 128 字。');
      return;
    }
    if (next.length > policy.maxFiles || next.some(item => item.size > policy.maxFileBytes) ||
      next.reduce((total, item) => total + item.size, 0) > policy.maxTotalBytes) {
      setError(`每条消息最多 ${policy.maxFiles} 个附件，单个不超过 ${policy.maxFileBytes / 1048576} MB，合计不超过 ${policy.maxTotalBytes / 1048576} MB。`);
      return;
    }
    setError('');
    draftId.current = '';
    setAttachments(next);
  }

  async function openAttachment(path: string, name: string) {
    try {
      const response = await chatFetch(path);
      downloadFile(await response.blob(), name);
    } catch (problem) { setError(String((problem as Error).message)); }
  }

  async function send(event: FormEvent) {
    event.preventDefault();
    if (sending || !view || !destinations || (!text.trim() && attachments.length === 0)) return;
    setSending(true);
    setError('');
    try {
      draftId.current ||= Array.from(crypto.getRandomValues(new Uint8Array(16)),
        byte => byte.toString(16).padStart(2, '0')).join('');
      const body = new FormData();
      body.set('id', draftId.current);
      body.set('text', text);
      body.set('target', recipient);
      for (const item of attachments) body.append(view.attachmentPolicy ? 'files' : 'photo', item);
      const message = await request<Message>(`/channels/${number}/messages`, { method: 'POST', body });
      followMessages.current = true;
      setView(current => current?.number === number ? {
        ...current, messages: [...current.messages.filter(item => item.id !== message.id), message],
        previous: recipient === 'channel' ? current.previous : message.deliveries.map(delivery => delivery.session),
      } : current);
      setTarget(recipient === 'channel' ? 'channel' : 'last');
      setText('');
      setAttachments([]);
      if (file.current) file.current.value = '';
      draftId.current = '';
    } catch (problem) { setError(String((problem as Error).message)); }
    finally { setSending(false); }
  }

  async function retry(message: string, session: string) {
    setError('');
    try { await request(`/channels/${number}/messages/${message}/retry/${session}`, { method: 'POST' }); }
    catch (problem) { setError(String((problem as Error).message)); }
  }

  function forward(reply: string) {
    draftId.current = '';
    setText(reply);
    setAttachments([]);
    if (file.current) file.current.value = '';
    setTarget(view?.sessions.length === 1 ? 'last' : '');
  }

  const sendDisabled = sending || !destinations || (!text.trim() && attachments.length === 0);
  const textInput = <textarea rows={embedded ? 1 : 3} value={text} maxLength={4000} disabled={sending}
    aria-label={embedded ? '频道消息' : undefined}
    placeholder={embedded ? (view?.sessions.length ? '输入消息' : '发送到频道') : undefined}
    onChange={event => { draftId.current = ''; setText(event.target.value); }} />;
  const attachmentInput = <input ref={file} type="file" accept={policy.extensions.join(',')} multiple={Boolean(view?.attachmentPolicy)}
    disabled={sending} hidden={embedded} onChange={event => addFiles(event.currentTarget)} />;
  const pendingFiles = attachments.length > 0 && <ul className="chat-file-list chat-draft-files" aria-label="待发送附件">
    {attachments.map(item => <li key={fileKey(item)}>
      <button type="button" className="chat-file-name" title={item.name}
        onClick={() => downloadFile(item, item.name)} aria-label={`打开附件 ${item.name}`}>{item.name}</button>
      <button type="button" className="desktop-chat-icon" aria-label={`移除附件 ${item.name}`} disabled={sending}
        onClick={() => {
          draftId.current = '';
          setError('');
          setAttachments(current => current.filter(entry => entry !== item));
        }}>×</button>
    </li>)}
  </ul>;

  return <section className="remote-narrow codex-chat" aria-labelledby="codex-heading">
    <h2 id="codex-heading">频道消息</h2>
    {rooms === undefined && <p role="status">正在连接频道…</p>}
    {rooms?.length === 0 && <p className="remote-secondary">使用 NI 邀请链接加入频道。</p>}
    {!!rooms?.length && (!embedded || rooms.length > 1) && <label className="remote-select">频道
      <select value={number} disabled={sending} onChange={event => { setError(''); setNumber(event.target.value); }}>
        {rooms.map(room => <option value={room.number} key={room.number}>{room.number}</option>)}
      </select>
    </label>}
    {error && <p role="alert">{error}</p>}
    {connectionError && <p role="status">{connectionError} 正在重连…</p>}
    {view && <>
      <ol className="codex-messages" aria-label="频道消息列表" aria-live="polite" ref={messages}
        tabIndex={embedded ? 0 : undefined} onScroll={embedded ? event => {
          const history = event.currentTarget;
          followMessages.current = history.scrollHeight - history.scrollTop - history.clientHeight < 42;
        } : undefined}>
        {view.messages.map(message => {
          const own = message.sender === view.member;
          const body = <>
            {message.photoType && <LegacyPhoto path={`/channels/${number}/messages/${message.id}/photo`} type={message.photoType} onLoad={scrollToLatest} />}
            {message.text && <p>{message.text}</p>}
            {!!message.attachments?.length && <ul className="chat-file-list" aria-label="消息附件">
              {message.attachments.map((item, index) => <li key={index}>
                <button type="button" className="chat-file-name" title={item.name} aria-label={`打开附件 ${item.name}`}
                  onClick={() => void openAttachment(`/channels/${number}/messages/${message.id}/attachments/${index}`, item.name)}>
                  {item.name}
                </button>
              </li>)}
            </ul>}
          </>;
          const entry = <article className={embedded ? 'codex-message' : 'card-content codex-message'}>
            <h3>{embedded && own ? '我' : message.name}</h3>
            {embedded ? <div className="desktop-message-body">{body}</div> : body}
            {message.deliveries.map(delivery => <div className="codex-delivery" key={delivery.session}>
              <strong>{delivery.name}</strong>
              {delivery.reply ? <p>{delivery.reply}</p> : <p className="remote-secondary">{delivery.error ?? states[delivery.status]}</p>}
              {delivery.reply && view.sessions.length > 0 && <Button label="转发回复" isDisabled={sending} onClick={() => forward(delivery.reply!)} />}
              {delivery.status === 'undelivered' && message.sender === view.member && view.sessions.some(session => session.id === delivery.session) &&
                <Button label="重试" onClick={() => void retry(message.id, delivery.session)} />}
            </div>)}
          </article>;
          return <li key={message.id} className={embedded && own ? 'desktop-message-own' : undefined}>
            {embedded ? entry : <Card>{entry}</Card>}
          </li>;
        })}
      </ol>
      <form className={embedded ? 'codex-chat desktop-chat-composer' : 'codex-chat'} onSubmit={send}>
        {(!embedded || view.sessions.length > 0 || recipient !== 'channel') && <label className="remote-select">
          {!embedded && '发给'}
          <select aria-label={embedded ? '发送对象' : undefined} value={recipient} disabled={sending}
            onChange={event => { draftId.current = ''; setTarget(event.target.value); }}>
            <option value="" disabled>请选择会话</option>
            <option value="channel">仅频道</option>
            <option value="last" disabled={!canReuse && view.sessions.length !== 1}>
              {canReuse ? '沿用上次 · ' + previous.join('、') : view.sessions.length === 1 ? view.sessions[0].name : '请选择会话'}
            </option>
            {view.sessions.map(session => <option value={session.id} key={session.id}>{session.name}</option>)}
            {view.sessions.length > 1 && <option value="all">全部会话</option>}
          </select>
        </label>}
        {embedded ? <>
          {attachmentInput}
          {pendingFiles}
          <div className="desktop-chat-input">
            {textInput}
            <span className="desktop-chat-measure" ref={draftMeasure} aria-hidden="true">{text}</span>
            <button type="button" className="desktop-chat-icon desktop-chat-add" aria-label="添加附件" title="添加附件"
              disabled={sending} onClick={() => file.current?.click()}>+</button>
            <button type="submit" className="desktop-chat-icon desktop-chat-send"
              aria-label={sending ? '正在发送…' : '发送'} title="发送" disabled={sendDisabled}>↑</button>
          </div>
        </> : <>
          <label className="remote-select">文字{textInput}</label>
          <label className="remote-select">附件{attachmentInput}</label>
          {pendingFiles}
          <Button type="submit" label={sending ? '正在发送…' : '发送'} isDisabled={sendDisabled} />
        </>}
      </form>
    </>}
  </section>;
}
