import { randomUUID } from 'node:crypto';
import { open, readdir, stat } from 'node:fs/promises';
import { createConnection } from 'node:net';
import { homedir } from 'node:os';
import { join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';

const sessionRoot = join(process.env.CODEX_HOME || join(homedir(), '.codex'), 'sessions');
const activeWindow = 30 * 60_000;
const chunkSize = 64 * 1024;

async function latestTurn(file, size) {
  const handle = await open(file);
  try {
    let carry = Buffer.alloc(0);
    for (let end = size; end > 0;) {
      const start = Math.max(0, end - chunkSize);
      const chunk = Buffer.alloc(end - start);
      const { bytesRead } = await handle.read(chunk, 0, chunk.length, start);
      const block = Buffer.concat([chunk.subarray(0, bytesRead), carry]);
      const boundary = start === 0 ? -1 : block.indexOf(10);
      if (boundary >= 0 || start === 0) {
        const lines = block.subarray(boundary + 1).toString('utf8').split('\n');
        for (const line of lines.reverse()) {
          if (!/"(?:task_started|task_complete|turn_aborted)"/.test(line)) continue;
          let event;
          try { event = JSON.parse(line); } catch { continue; }
          if (event.type !== 'event_msg') continue;
          const type = event.payload?.type;
          if (type === 'task_started') return Date.parse(event.timestamp) || 0;
          if (type === 'task_complete' || type === 'turn_aborted') return 0;
        }
        carry = block.subarray(0, boundary);
      } else {
        carry = block;
      }
      end = start;
    }
    return 0;
  } finally {
    await handle.close();
  }
}

const turns = new Map();

async function getActivity() {
  const now = Date.now();
  const files = await readdir(sessionRoot, { recursive: true, withFileTypes: true })
    .catch(error => {
      if (error.code === 'ENOENT') return [];
      throw error;
    });
  const seen = new Set();
  let started = 0;
  for (const entry of files) {
    if (!entry.isFile() || !entry.name.endsWith('.jsonl')) continue;
    const file = join(entry.parentPath, entry.name);
    let info;
    try { info = await stat(file); } catch (error) {
      if (error.code === 'ENOENT') continue;
      throw error;
    }
    if (now - info.mtimeMs > activeWindow) continue;
    seen.add(file);
    let turn = turns.get(file);
    if (turn?.size !== info.size || turn?.mtime !== info.mtimeMs) {
      try {
        turn = { size: info.size, mtime: info.mtimeMs, started: await latestTurn(file, info.size) };
      } catch (error) {
        if (error.code === 'ENOENT') continue;
        throw error;
      }
      turns.set(file, turn);
    }
    started = Math.max(started, turn.started);
  }
  for (const file of turns.keys()) {
    if (!seen.has(file)) turns.delete(file);
  }
  const buttons = [{
    label: 'Скачать Codex Tool',
    url: 'https://github.com/AfonasGa/CodexTool/releases/latest/download/CodexTool.exe',
  }];
  if (!started) return { details: 'Ожидает задачу', instance: false, buttons };
  return {
    details: 'Работает над задачей',
    timestamps: { start: Math.floor(started / 1000) },
    instance: false,
    buttons,
  };
}

function connect(pipe, clientId) {
  return new Promise((resolve, reject) => {
    const socket = createConnection(pipe);
    let pending = Buffer.alloc(0);
    let ready = false;
    const timeout = setTimeout(() => socket.destroy(new Error('Discord IPC timeout')), 2500);
    function send(opcode, data) {
      const body = Buffer.from(JSON.stringify(data));
      const header = Buffer.alloc(8);
      header.writeUInt32LE(opcode);
      header.writeUInt32LE(body.length, 4);
      socket.write(Buffer.concat([header, body]));
    }
    socket.once('connect', () => send(0, { v: 1, client_id: clientId }));
    socket.on('error', reject);
    socket.once('close', () => {
      clearTimeout(timeout);
      reject(new Error('Discord закрыл IPC-соединение'));
    });
    socket.on('data', data => {
      pending = Buffer.concat([pending, data]);
      while (pending.length >= 8) {
        const opcode = pending.readUInt32LE(0);
        const length = pending.readUInt32LE(4);
        if (length > 1024 * 1024) {
          socket.destroy(new Error('Слишком большой ответ Discord IPC'));
          return;
        }
        if (pending.length < 8 + length) return;
        let message;
        try { message = JSON.parse(pending.toString('utf8', 8, 8 + length)); } catch {
          socket.destroy(new Error('Некорректный ответ Discord IPC'));
          return;
        }
        pending = pending.subarray(8 + length);
        if (opcode === 3) send(4, message);
        if (opcode === 2 || message.evt === 'ERROR') {
          const reason = message.data?.message || message.message || 'Discord отклонил RPC';
          console.error(reason);
          socket.destroy(new Error(reason));
          return;
        }
        if (!ready && opcode === 1 && message.evt === 'READY') {
          ready = true;
          clearTimeout(timeout);
          resolve({
            socket,
            setActivity(activity) {
              send(1, { cmd: 'SET_ACTIVITY', args: { pid: process.pid, activity }, nonce: randomUUID() });
            },
          });
        }
      }
    });
  });
}

async function connectDiscord(clientId) {
  for (let index = 0; index < 10; index++) {
    const pipe = String.raw`\\.\pipe\discord-ipc-${index}`;
    try { return await connect(pipe, clientId); } catch { /* Try the next client. */ }
  }
  return null;
}

const clientId = process.argv[2] || process.env.DISCORD_CLIENT_ID;
if (process.argv[2] === '--status') {
  console.log(await getActivity());
} else if (!/^\d{17,20}$/.test(clientId ?? '')) {
  console.error('Запуск: node rpc.mjs <Discord Application ID>');
  process.exitCode = 1;
} else {
  let discord;
  let lastActivity;
  const shutdown = () => {
    if (!discord || discord.socket.destroyed) process.exit(0);
    discord.setActivity(null);
    discord.socket.end(() => process.exit(0));
    setTimeout(() => process.exit(0), 500).unref();
  };
  process.once('SIGINT', shutdown);
  process.once('SIGTERM', shutdown);

  console.log('Codex RPC запущен. Ожидание Discord…');
  while (true) {
    if (!discord || discord.socket.destroyed) {
      discord = await connectDiscord(clientId);
      lastActivity = undefined;
    }
    if (discord && !discord.socket.destroyed) {
      try {
        const activity = await getActivity();
        const key = JSON.stringify(activity);
        if (key !== lastActivity) {
          discord.setActivity(activity);
          lastActivity = key;
          console.log(activity.details);
        }
      } catch (error) {
        console.error('Не удалось прочитать состояние Codex:', error.message);
      }
    }
    await delay(5000);
  }
}
