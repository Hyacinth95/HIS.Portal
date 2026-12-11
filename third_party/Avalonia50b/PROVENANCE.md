# Accepted Avalonia 50b closure

- Upstream: https://github.com/AvaloniaUI/Avalonia
- Commit: `50b69304528a260e676b38e2178a7d54ec48d0c0`.
- Import: the final Round35 integration of 2026-11-20; adopted into the main line on 2026-12-11.
- `lib/` contains the frozen framework closure used by that integration. Base and Skia were rebuilt together with the local font fixes; platform companions originate from the same-commit `12.2.999-cibuild0101076-alpha` build. These are not interchangeable with unpatched NuGet assemblies of the same version.
- `patches/` contains the complete final versions of the 12 upstream files changed by the integration: ten font/render/build source files, `Directory.Packages.props` and `global.json`. `MANIFEST.sha256` fingerprints the imported binaries, signing key, license and overlay source.
- License: MIT, see `LICENSE.md`. `lib/avalonia.snk` is Avalonia's upstream distributed assembly signing key, retained for the compatible DataGrid source build.

## Reconstructing the patched source

1. Check out the exact upstream commit, including its submodules, in a separate build directory.
2. Overlay the files under `patches/` at the same relative paths. Do not edit the main application's fonts while reconstructing the framework.
3. Use the SDK selected by the overlaid `global.json`. Build `src/Avalonia.Base/Avalonia.Base.csproj` and `src/Skia/Avalonia.Skia/Avalonia.Skia.csproj` in Release/net10.0, with `AvsSkipBuildingLegacyTargetFrameworks=true` and `AvsSkipBuildingNextTargetFrameworks=true`.
4. Treat Base and Skia as one build; rebuild the compatible DataGrid against the resulting closure. Platform companion assemblies must remain from the pinned commit.

The checked-in closure allows an ordinary portal clone to build without downloading historical nightly packages or referring to a workstation's experiment folders. Framework reconstruction is separate from the ordinary application build. PDB/build paths may change binary hashes on a fresh framework build; imported hashes identify the accepted frozen build, not a claim of cross-path byte reproducibility.
