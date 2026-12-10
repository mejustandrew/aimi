import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { modelParserRegistry } from '../../src/modelParserRegistry.js';
import { createInputSet } from '../../src/modelInput.js';
import { reportForExport } from '../../src/reportDownload.js';

const cli = process.argv[2] ?? fileURLToPath(new URL('../Cli/bin/Debug/net10.0-windows/ai-model-inspector-cli.exe', import.meta.url));
const artifacts = new URL('../artifacts/', import.meta.url);
await mkdir(artifacts, { recursive: true });
const work = await mkdtemp(join(fileURLToPath(artifacts), 'smoke-'));
const folder = join(work, 'models');
const output = join(work, 'report.json');

function run(args, expected = 0) {
  const { status, stdout, stderr, error } = spawnSync(cli, args, { encoding: 'utf8', timeout: 60_000 });
  if (error) throw error;
  assert.equal(status, expected, stderr);
  return { stdout, stderr };
}

try {
  await mkdir(join(folder, '.git'), { recursive: true });
  const name = 'weights.safetensors';
  const header = Buffer.from(JSON.stringify({ weight: { dtype: 'F32', shape: [1], data_offsets: [0, 4] } }));
  const prefix = Buffer.alloc(8);
  prefix.writeBigUInt64LE(BigInt(header.length));
  const safetensors = Buffer.concat([prefix, header, Buffer.alloc(4)]);
  const weights = join(folder, name);
  await writeFile(weights, safetensors);
  await writeFile(join(folder, '.git', 'ignored.txt'), 'ignored');
  await writeFile(join(folder, 'config.json'), '{"model_type":"example"}');
  await writeFile(join(folder, 'model.safetensors.index.json'), JSON.stringify({ weight_map: { weight: name } }));

  const fromSite = await modelParserRegistry.inspect(createInputSet([new File([safetensors], name)]));
  assert.deepEqual(JSON.parse(run(['inspect', '--format', 'json', weights]).stdout), reportForExport(fromSite, [name]));
  assert.deepEqual(JSON.parse(run(['inspect', folder]).stdout).inputs, ['models/model.safetensors.index.json', 'models/weights.safetensors']);
  const inventory = JSON.parse(run(['inventory', folder]).stdout);
  assert.equal(inventory.entries.length, 3);
  assert.equal(inventory.entries[0].model.type, 'example');
  assert.equal(inventory.validation[0].report.status, 'complete');

  const onnx = Uint8Array.of(0x08, 0x08, 0x3a, 0x03, 0x12, 0x01, 0x67);
  const onnxPath = join(work, 'model.onnx');
  await writeFile(onnxPath, onnx);
  assert.equal(run(['inspect', '--sha256', '--output', output, onnxPath]).stdout, '');
  const written = JSON.parse(await readFile(output, 'utf8'));
  assert.equal(written.format, 'onnx');
  assert.deepEqual(written.fileHash, {
    algorithm: 'SHA-256', value: createHash('sha256').update(onnx).digest('hex'),
  });
  assert.match(run(['inspect', '-o', output, onnxPath], 1).stderr, /already exists/);
  assert.equal(JSON.parse(run(['inspect', weights, onnxPath]).stdout).length, 2);

  const xmlPath = join(work, 'model.xml');
  const binPath = join(work, 'model.bin');
  await writeFile(xmlPath, '<net name="example" version="11"><layers/><edges/></net>');
  await writeFile(binPath, '');
  const ir = JSON.parse(run(['inspect', xmlPath, binPath]).stdout);
  assert.equal(ir.format, 'openvino');
  assert.deepEqual(ir.inputs, ['model.xml', 'model.bin']);

  assert.equal(run(['inspect', '--format', 'yaml', weights], 2).stdout, '');
  const unsupported = join(work, 'unsupported.txt');
  await writeFile(unsupported, 'Plain text');
  assert.match(run(['inspect', unsupported], 1).stderr, /No supported model file/);

  const brokenOnnx = join(work, 'broken.onnx');
  await writeFile(brokenOnnx, Buffer.of(0xff));
  const unusedOutput = join(work, 'incomplete.json');
  assert.equal(run(['inspect', weights, brokenOnnx], 1).stdout, '');
  run(['inspect', weights, brokenOnnx, '--output', unusedOutput], 1);
  await assert.rejects(readFile(unusedOutput), { code: 'ENOENT' });

  const longText = '🌍'.repeat(600_000);
  const ggufPrefix = Buffer.alloc(24);
  ggufPrefix.write('GGUF');
  ggufPrefix.writeUInt32LE(3, 4);
  ggufPrefix.writeBigUInt64LE(1n, 16);
  const key = Buffer.from('general.description');
  const keyLength = Buffer.alloc(8);
  keyLength.writeBigUInt64LE(BigInt(key.length));
  const value = Buffer.from(longText);
  const valueHeader = Buffer.alloc(12);
  valueHeader.writeUInt32LE(8); // GGUF string.
  valueHeader.writeBigUInt64LE(BigInt(value.length), 4);
  const bigModel = join(work, 'large-report.gguf');
  const bigReport = join(work, 'large-report.json');
  await writeFile(bigModel, Buffer.concat([ggufPrefix, keyLength, key, valueHeader, value]));
  run(['inventory', bigModel, '-o', bigReport]);
  assert.equal(JSON.parse(await readFile(bigReport, 'utf8')).entries[0].report.metadata['general.description'], longText);

  console.log('Desktop CLI smoke test passed.');
} finally {
  await rm(work, { recursive: true, force: true });
}
