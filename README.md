# AI Model Inspector for Windows

The WPF application runs the same Inspector, Compare, folder inventory, and Memory Estimator screens as the site. The console application uses the same browser parsers and JSON export rules through the shared `Inspector.Engine` library. Both applications inspect local files through WebView2.

## Build and run

Use Windows with the .NET 10 SDK, the Microsoft Edge WebView2 Evergreen Runtime, and Node.js/npm. Run these commands from the parent web repository:

```powershell
git submodule update --init desktop
npm ci
node desktop/tools/build-assets.mjs
dotnet build desktop/Inspector.slnx
dotnet run --project desktop/Gui/Inspector.Gui.csproj --no-build
```

The asset build creates the offline site and CLI bundle from the parent checkout. Rebuild the assets after changing the parent web code. Node.js is a build dependency. At runtime, a normal framework-dependent build needs the .NET 10 Desktop Runtime and WebView2. Keep the executable, its DLLs, and the bundled `web` directory together. Use `dotnet publish` on either app project to create its deployment directory.

## Console

```powershell
$cli = '.\desktop\Cli\bin\Debug\net10.0-windows\ai-model-inspector-cli.exe'
& $cli inspect 'C:\Models\model.gguf'
& $cli inspect 'C:\Models\Repository' --format json --output 'C:\Reports\model.json'
& $cli inspect 'C:\Models\network.xml' 'C:\Models\network.bin' -o 'C:\Reports\openvino.json'
& $cli inspect --sha256 'C:\Models\model.onnx'
& $cli inventory 'C:\Models\Repository'
& $cli --help
```

- `inspect` detects models and groups explicitly selected companions. Pass the folder or all applicable files to include shards, weights, or projectors. For an ambiguous GGUF pair, pass `--model` and `--projector` with paths relative to the selection, including the folder name when passing one folder.
- A single model produces the same JSON object as the site's download. Independent models produce an array in selection order. Single-file GGUF and ONNX reports can include the same SHA-256 field that the site adds after fingerprinting. Fingerprinting reads the full file and is opt-in in the CLI.
- `inventory` mirrors the site's folder view. It returns file properties, config previews, per-file reports or errors, and SafeTensors index validation.
- The default output is UTF-8 JSON on stdout. `--output` writes to a new file in an existing directory and leaves stdout empty. The CLI stages the report in a temporary file until inspection succeeds, using the destination directory for `--output` or the system temp directory for stdout. Errors go to stderr. Exit codes are 0 for success, 1 for an inspection or I/O error, 2 for invalid arguments, and 130 after cancellation.
- Folder traversal skips Git metadata and filesystem links. Pass any linked model files individually if you want to inspect them.

See the [feature inventory and verification notes](docs/features.md) for the application boundaries and parser coverage.
