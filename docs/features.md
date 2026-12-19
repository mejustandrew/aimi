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

The shared .NET engine detects and groups selected files, reads their model metadata, and creates reports for WPF and the CLI. Model inspection reads headers, metadata, and graph declarations locally. The GUI reads the bundled samples and documentation as data. ONNX dependency tracing includes the first graph node and recognizes both packed and unpacked tensor dimensions.

Build the desktop solution with `dotnet build desktop/Inspector.slnx` from the parent repo. Run `node desktop/test/smoke.mjs` to check CLI output against representative web fixtures and exercise folder inventory and atomic file output. For GUI changes, open the WPF app and check Inspect, Compare, the Memory Estimator, folder inventory, and Samples.
