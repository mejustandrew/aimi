# Desktop features

| Area | WPF app | Console |
| --- | --- | --- |
| Input | Files, folders, and drag and drop | One or more file or folder paths |
| Format detection | GGUF, ONNX, SafeTensors, MLX, NumPy NPY and NPZ, OpenVINO IR, TFLite, standalone Core ML | Same registry |
| Companion selection | GGUF projector pairing, SafeTensors/MLX indexes and shards, OpenVINO XML and BIN | Same selection rules and optional explicit GGUF pairing |
| Model reports | Summary, metadata, tensor and graph tables, warnings, and JSON download | JSON on stdout or in a user-specified file |
| Folder inspection | File inventory, JSON previews, per-file inspection, and SafeTensors index validation | `inventory` JSON with the same inspection data |
| Graph analysis | ONNX interfaces, node details, dependency trace, and same-format report comparison | Raw report fields, graph declarations, and warnings |
| Memory planning | GGUF and ONNX inference estimates and the standalone parameter-based estimator | Inspection data for downstream automation |
| SHA-256 | Single-file GGUF and ONNX fingerprints | `inspect --sha256` for single-file GGUF and ONNX |
| Reference material | Bundled docs, samples, and format guides | CLI help |

The parent web project owns model detection, parsing, report construction, and the interactive screens. `tools/build-assets.mjs` builds them into `artifacts/web` and bundles the CLI entry page against those same JavaScript modules. `Inspector.Engine` hosts the offline assets and supplies Chromium File objects for console selections. Model data stays inside the local browser inspection flow, with the result returned to .NET for stdout or file output. The console requires Windows with a user session that supports WebView2 window creation.

For parser changes, run the web tests from the parent repo. For changes to file selection, the browser host, or output, build the desktop solution and run `node desktop/test/smoke.mjs`. For visual changes, open the WPF app and check Inspect, Compare, the Memory Estimator, folder selection, and a sample page. These are existing web features hosted locally, so their web tests and fixtures remain the starting point.
