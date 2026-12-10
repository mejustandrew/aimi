import { createFolderInspection, folderInspectionOrder } from '../../src/folderInspection.js';
import { resolveModelSelection } from '../../src/modelSelection.js';
import { reportForExport } from '../../src/reportDownload.js';

async function fingerprint(file) {
  const worker = new Worker(new URL('../../src/hashWorker.js', import.meta.url), { type: 'module' });
  try {
    return await new Promise((resolve, reject) => {
      worker.onmessage = ({ data }) => {
        if (data.type === 'complete') resolve({ algorithm: data.algorithm, value: data.value });
        if (data.type === 'error') reject(new Error(data.message));
      };
      worker.onerror = (error) => reject(new Error(error.message || 'The hash worker failed.'));
      worker.postMessage({ type: 'hash', file });
    });
  } finally {
    worker.terminate();
  }
}

async function writeJson(value, send, indent = '') {
  const json = JSON.stringify(value, null, 2);
  const chunkSize = 1024 * 1024;
  for (let start = 0; start < json.length;) {
    let end = Math.min(start + chunkSize, json.length);
    // Keep a UTF-16 surrogate pair together when a chunk ends inside one.
    const last = json.charCodeAt(end - 1);
    if (end < json.length && last >= 0xD800 && last <= 0xDBFF) end -= 1;
    const chunk = json.slice(start, end);
    await send(indent ? chunk.replaceAll('\n', '\n' + indent) : chunk);
    start = end;
  }
}

async function inspect(files, { ggufPair, sha256 }, send) {
  const candidates = await resolveModelSelection(files, { ggufPair });
  if (!candidates.length) throw new Error('No supported model file found in the selected inputs.');
  const multiple = candidates.length > 1;
  let separator = '[\n  ';
  for (const candidate of candidates) {
    const { primary, entries } = candidate.group;
    try {
      let report = await candidate.inspect();
      if (sha256 && entries.length === 1 && (report.format === 'gguf' || report.format === 'onnx')) {
        report = { ...report, fileHash: await fingerprint(primary.file) };
      }
      if (multiple) await send(separator);
      await writeJson(reportForExport(report, entries.map(({ path }) => path)), send, multiple ? '  ' : '');
      separator = ',\n  ';
    } catch (error) {
      throw new Error(`Could not inspect ${primary.path}. ${error.message}`, { cause: error });
    }
  }
  if (multiple) await send('\n]');
}

async function inventory(files, send) {
  const inspection = createFolderInspection(files);
  const ordered = [...files].sort((a, b) => folderInspectionOrder(a.path) - folderInspectionOrder(b.path));
  let separator = '{\n  "entries": [\n    ';
  for (const { path, file } of ordered) {
    const { report, paths, ...details } = await inspection.inspect(path);
    await send(separator);
    await writeJson({
      path,
      size: file.size,
      lastModified: new Date(file.lastModified).toISOString(),
      ...details,
      ...(report && { report: reportForExport(report, paths) }),
    }, send, '    ');
    separator = ',\n    ';
  }
  await send('\n  ],\n  "validation": [');
  separator = '\n    ';
  for (const { path, report, paths } of await inspection.finish()) {
    await send(separator);
    await writeJson({ path, report: reportForExport(report, paths) }, send, '    ');
    separator = ',\n    ';
  }
  await send(separator.startsWith(',') ? '\n  ]\n}' : ']\n}');
}

function start(host) {
  // Wait for the host to finish writing each chunk before sending the next one.
  const send = (chunk) => new Promise(resolve => {
    host.addEventListener('message', resolve, { once: true });
    host.postMessage(chunk);
  });
  host.addEventListener('message', async ({ data }) => {
    try {
      const selected = Array.from(document.querySelector('#models').files);
      if (selected.length !== data.files.length) throw new Error('The browser could not open all selected files.');
      const files = selected.map((file, index) => {
        const { name, path } = data.files[index];
        if (file.name !== name) throw new Error(`The browser returned an unexpected file for ${path}.`);
        return { file, path };
      });
      if (data.inventory) await inventory(files, send);
      else await inspect(files, data, send);
      await send('\n');
      host.postMessage({ complete: true });
    } catch (error) {
      host.postMessage({ error: error.message || 'Inspection failed.' });
    }
  }, { once: true });
  host.postMessage({ ready: true });
}

start(chrome.webview);
