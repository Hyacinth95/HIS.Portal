# Compatible DataGrid snapshot

- Upstream: https://github.com/AvaloniaUI/Avalonia.Controls.DataGrid
- Commit: `1e12211eb0c52a09e314ca57a344147c37d0a26c` (12.1.2).
- `source/` preserves the source imported by Round35, including its explicitly adapted `Avalonia.Controls.DataGrid.50b.csproj`.
- `lib/` is the Round35 source build against the patched 50b framework closure, not the stock NuGet 12.1.2 runtime assembly.
- License: MIT, see `LICENSE`. Exact imported file hashes are in `MANIFEST.sha256`.

To rebuild, use a separate output directory and build `source/Avalonia.Controls.DataGrid.50b.csproj` in Release with `-p:FrameworkRoot=<absolute path to the matching Avalonia50b/lib>`. Host, App and the vendored Fluent UI project must all reference the same result through `DataGridRoot`.
