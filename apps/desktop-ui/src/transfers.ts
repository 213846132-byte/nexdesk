import type { FsEntry } from '@nexdesk/protocol';
import type { GatewayApi } from './api';

const chunkSize = 192 * 1024;
const maxBytes = 256 * 1024 * 1024;

function checkSize(size: number) {
  if (!Number.isSafeInteger(size) || size < 0 || size > maxBytes) throw Error('桌面端单文件限 256 MiB');
}

async function digest(data: ArrayBuffer) {
  const hash = await crypto.subtle.digest('SHA-256', data);
  return Array.from(new Uint8Array(hash), byte => byte.toString(16).padStart(2, '0')).join('');
}

function encode(bytes: Uint8Array) {
  let text = '';
  for (let i = 0; i < bytes.length; i += 8192) text += String.fromCharCode(...bytes.subarray(i, i + 8192));
  return btoa(text);
}

type Progress = (count: number, size: number) => void;

export async function upload(api: GatewayApi, id: string, dir: string, file: File, signal: AbortSignal, progress: Progress) {
  checkSize(file.size);
  if (!dir || !file.name || /[\\/:*?"<>|\x00-\x1f]|[. ]$/.test(file.name)) throw Error('请检查目录和文件名');
  const separator = dir.includes('\\') ? '\\' : '/';
  const prefix = dir.replace(/[\\/]+$/, '') + separator;
  const temp = prefix + '.nexdesk-' + crypto.randomUUID() + '.part';
  const hash = await digest(await file.arrayBuffer());
  let started = false;
  try {
    let offset = 0;
    do {
      const bytes = new Uint8Array(await file.slice(offset, offset + chunkSize).arrayBuffer());
      signal.throwIfAborted();
      const final = offset + bytes.length === file.size;
      const res = await api.rpc(id, 'fs.upload_chunk', {
        path: temp, offset, totalSize: file.size, dataBase64: encode(bytes),
        final, publishName: file.name, ...(final ? {expectedSha256: hash} : {}),
      });
      started = true;
      offset += bytes.length;
      if (res.bytesWritten !== offset || res.completed !== final) throw Error('远端回报的分片进度不匹配');
      if (final && (res.sha256 !== hash || res.path !== prefix + file.name)) {
        throw Error('对方版本未确认文件校验和保存，请升级被控端');
      }
      progress(offset, file.size);
    } while (offset < file.size);
  } catch (error) {
    if (started) await api.rpc(id, 'fs.delete', {path: temp, recursive: false}).catch(() => {});
    throw error;
  }
}

export async function download(api: GatewayApi, id: string, entry: FsEntry, signal: AbortSignal, progress: Progress) {
  checkSize(entry.size);
  const parts: ArrayBuffer[] = [];
  let offset = 0;
  do {
    signal.throwIfAborted();
    const res = await api.rpc(id, 'fs.download_chunk', {path: entry.path, offset, chunkSize});
    if (res.offset !== offset || res.totalSize !== entry.size) throw Error('远程文件大小已变化，请刷新目录');
    const chunk = Uint8Array.from(atob(res.dataBase64), ch => ch.charCodeAt(0));
    if (chunk.length > chunkSize || (!res.eof && !chunk.length) || offset + chunk.length > entry.size ||
        (offset + chunk.length === entry.size) !== res.eof || await digest(chunk.buffer) !== res.sha256) {
      throw Error('下载长度或 SHA-256 校验失败');
    }
    parts.push(chunk.buffer);
    offset += chunk.length;
    progress(offset, entry.size);
  } while (offset < entry.size);
  signal.throwIfAborted();
  return new Blob(parts, {type: 'application/octet-stream'});
}
