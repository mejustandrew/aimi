import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { modelParserRegistry } from '../../src/modelParserRegistry.js';
import { createInputSet } from '../../src/modelInput.js';
import { resolveModelSelection } from '../../src/modelSelection.js';
import { reportForExport } from '../../src/reportDownload.js';
import { graphBytes } from '../../test/fixtures/tflite.js';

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

async function checkReport(name, bytes) {
  const path = join(work, name);
  await writeFile(path, bytes);
  const expected = await modelParserRegistry.inspect(createInputSet([new File([bytes], name)]));
  assert.deepEqual(JSON.parse(run(['inspect', path]).stdout),
    JSON.parse(JSON.stringify(reportForExport(expected, [name]))), name);
}

function npy() {
  const header = "{'descr': '<f4', 'fortran_order': True, 'shape': (2, 3), }";
  const padded = Buffer.from(header.padEnd(Math.ceil((header.length + 11) / 64) * 64 - 11, ' ') + '\n');
  const prefix = Buffer.from([0x93, 0x4e, 0x55, 0x4d, 0x50, 0x59, 1, 0, 0, 0]);
  prefix.writeUInt16LE(padded.length, 8);
  return Buffer.concat([prefix, padded, Buffer.alloc(24)]);
}

function storedNpz(bytes) {
  let crc = 0xffffffff;
  for (const byte of bytes) {
    crc ^= byte;
    for (let bit = 0; bit < 8; bit++)
      crc = (crc >>> 1) ^ (crc & 1 ? 0xedb88320 : 0);
  }
  crc = (crc ^ 0xffffffff) >>> 0;
  const name = Buffer.from('weight.npy');
  const local = Buffer.alloc(30);
  local.writeUInt32LE(0x04034b50);
  local.writeUInt16LE(20, 4);
  local.writeUInt32LE(crc, 14);
  local.writeUInt32LE(bytes.length, 18);
  local.writeUInt32LE(bytes.length, 22);
  local.writeUInt16LE(name.length, 26);
  const central = Buffer.alloc(46);
  central.writeUInt32LE(0x02014b50);
  central.writeUInt16LE(20, 4);
  central.writeUInt16LE(20, 6);
  central.writeUInt32LE(crc, 16);
  central.writeUInt32LE(bytes.length, 20);
  central.writeUInt32LE(bytes.length, 24);
  central.writeUInt16LE(name.length, 28);
  const footer = Buffer.alloc(22);
  footer.writeUInt32LE(0x06054b50);
  footer.writeUInt16LE(1, 8);
  footer.writeUInt16LE(1, 10);
  footer.writeUInt32LE(central.length + name.length, 12);
  footer.writeUInt32LE(local.length + name.length + bytes.length, 16);
  return Buffer.concat([local, name, bytes, central, name, footer]);
}

function gguf(metadata) {
  const header = Buffer.alloc(24);
  header.write('GGUF');
  header.writeUInt32LE(3, 4);
  header.writeBigUInt64LE(BigInt(Object.keys(metadata).length), 16);
  const fields = [header];
  for (const [key, value] of Object.entries(metadata)) {
    const type = Buffer.alloc(4);
    type.writeUInt32LE(8);
    fields.push(text(key), type, text(value));
  }
  return Buffer.concat(fields);

  function text(value) {
    const bytes = Buffer.from(value);
    const length = Buffer.alloc(8);
    length.writeBigUInt64LE(BigInt(bytes.length));
    return Buffer.concat([length, bytes]);
  }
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
  await checkReport('graph.onnx', onnx);
  const field = (number, payload) => {
    const bytes = Buffer.from(payload);
    return Buffer.concat([Buffer.of(number * 8 + 2, bytes.length), bytes]);
  };
  const firstNode = field(1, Buffer.concat([field(1, 'x'), field(2, 'y'), field(4, 'Identity')]));
  const traceGraph = Buffer.concat([firstNode, field(11, field(1, 'x')), field(12, field(1, 'y'))]);
  const traceOnnx = join(work, 'first-node.onnx');
  await writeFile(traceOnnx, Buffer.concat([Buffer.of(8, 8), field(7, traceGraph)]));
  const trace = JSON.parse(run(['inspect', traceOnnx]).stdout).graph.dependencyTrace;
  assert.deepEqual(trace.forward.nodeIds, [0]);
  assert.deepEqual(trace.backward.nodeIds, [0]);
  assert.deepEqual(trace.outputSummaries[0].connectedStarts, ['x']);

  await checkReport('array.onnx', npy());
  await checkReport('arrays.npz', storedNpz(npy()));
  await checkReport('renamed-tflite.onnx', Buffer.concat([graphBytes, Buffer.alloc(64 * 1024)]));
  await checkReport('model.mlmodel', Buffer.from([0x08, 4, 0x12, 0, 0x9a, 0x19, 0]));
  await checkReport('config.json', Buffer.from('{"model_type":"llama","hidden_size":1024}'));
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

  const baseModel = gguf({ 'general.architecture': 'llama', 'general.type': 'model' });
  const projector = gguf({ 'general.architecture': 'clip', 'general.type': 'mmproj' });
  const baseName = 'example-Q4_K_M.gguf';
  const projectorName = 'mmproj-example-F16.gguf';
  await writeFile(join(work, baseName), baseModel);
  await writeFile(join(work, projectorName), projector);
  const [webPair] = await resolveModelSelection([new File([baseModel], baseName), new File([projector], projectorName)]);
  assert.deepEqual(JSON.parse(run(['inspect', join(work, baseName), join(work, projectorName)]).stdout),
    reportForExport(await webPair.inspect(), [baseName, projectorName]));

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
