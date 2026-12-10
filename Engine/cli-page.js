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

export async function inspect(files, { ggufPair, sha256 }) {
  const candidates = await resolveModelSelection(files, { ggufPair });
  if (!candidates.length) throw new Error('No supported model file found in the selected inputs.');
  const reports = [];
  for (const candidate of candidates) {
    const { primary, entries } = candidate.group;
    try {
      let report = await candidate.inspect();
      if (sha256 && entries.length === 1 && (report.format === 'gguf' || report.format === 'onnx')) {
        report = { ...report, fileHash: await fingerprint(primary.file) };
      }
      reports.push(reportForExport(report, entries.map(({ path }) => path)));
    } catch (error) {
      throw new Error(`Could not inspect ${primary.path}. ${error.message}`, { cause: error });
    }
  }
  return reports.length === 1 ? reports[0] : reports;
}

export async function inventory(files) {
  const inspection = createFolderInspection(files);
  const ordered = [...files].sort((a, b) => folderInspectionOrder(a.path) - folderInspectionOrder(b.path));
  const entries = [];
  for (const { path, file } of ordered) {
    const { report, paths, ...details } = await inspection.inspect(path);
    entries.push({
      path,
      size: file.size,
      lastModified: new Date(file.lastModified).toISOString(),
      ...details,
      ...(report && { report: reportForExport(report, paths) }),
    });
  }
  const validation = (await inspection.finish()).map(({ path, report, paths }) => ({
    path, report: reportForExport(report, paths),
  }));
  return { entries, validation };
}

if (globalThis.chrome?.webview) {
  const host = chrome.webview;
  host.addEventListener('message', async ({ data }) => {
    try {
      const selected = Array.from(document.querySelector('#models').files);
      if (selected.length !== data.files.length) throw new Error('The browser could not open all selected files.');
      const files = selected.map((file, index) => {
        const { name, path } = data.files[index];
        if (file.name !== name) throw new Error(`The browser returned an unexpected file for ${path}.`);
        return { file, path };
      });
      const result = await (data.inventory ? inventory(files) : inspect(files, data));
      host.postMessage({ report: JSON.stringify(result, null, 2) });
    } catch (error) {
      host.postMessage({ error: error.message || 'Inspection failed.' });
    }
  }, { once: true });
  host.postMessage({ ready: true });
}
