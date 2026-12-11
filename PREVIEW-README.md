# Avalonia Variable Font isolated preview

> Historical preview record. On 2026-12-11 its history and independent App layout fixes were integrated into the main line. The final R35 font/framework implementation supersedes the nightly dependency setup below. Use `docs/verification/MAIN-INTEGRATION-20261211.md` and `scripts/build-main.ps1` for the current build; this document's old executable paths and "do not merge" instruction describe the original preview only.

This worktree is a **non-production, reversible candidate**. The main repository remains at
`1f379b6e754b2bb47c600fb1ad3ff6e4430383dd`; do not merge this branch into `master`.

- Branch: `codex/avaclient-variable-font-preview`
- Parent: `1f379b6e754b2bb47c600fb1ad3ff6e4430383dd`
- Worktree: `F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal-variable-preview`
- Avalonia: `12.2.999-cibuild0101076-alpha` for Avalonia/Desktop/Skia/ColorPicker/Themes
- DataGrid: `12.2.999-cibuild0068044-alpha` (the published Avalonia DataGrid build for this line)
- WebView: `Avalonia.Controls.WebView 12.0.1` is intentionally **not** version-bumped; it is a separate
  package cadence and does not contain the Variable Font API.
- NuGet feed: `NuGet.config` prefers `artifacts/nightly-feed` (populated by the bootstrap script),
  then nuget.org, then the official Avalonia nightly feed. `packages.lock.json` is committed for every
  solution project.

## Run the preview

Prerequisite: the `artifacts/nightly-feed` packages are restored. The committed candidate includes
the built preview binaries under `artifacts/preview-build/bin`; these are ignored build artifacts,
not source.

Absolute executables:

- `F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal-variable-preview\artifacts\preview-build\bin\HIS.Portal.Host\debug\HIS.Portal.Host.exe`
- `F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal-variable-preview\artifacts\preview-build\bin\HIS.Portal.App\debug\HIS.Portal.App.exe`

Start scripts (they launch the candidate path; they do not replace or install the normal app):

```powershell
powershell -File F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal-variable-preview\scripts\preview\start-host.ps1
powershell -File F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal-variable-preview\scripts\preview\start-app.ps1
```

Host starts with `--no-plugins` and a candidate-local store/diagnostics directory. App starts with a
candidate-local WebView2 profile. Neither script writes to the normal user application profile.

Rebuild/bootstrap:

```powershell
powershell -File ...\scripts\preview\bootstrap-nightly.ps1
dotnet build HIS.Portal.slnx -c Debug -p:Platform=x64 -p:ArtifactsPath=...\artifacts\preview-build
```

## Font behavior

- Semantic Display: `Segoe UI Variable Display` with explicit `FontVariations`
  (`wght=600/700`, `opsz` by size) for H1/H1Large/H2 and display headings.
- Semantic Text: `Segoe UI Variable Text` with explicit `wght=400/600/700`, `opsz` by size
  for body/section/card/label/button/nav text.
- H1 remains 20/28/600/0.2.
- CJK fallback remains `Microsoft YaHei UI`; actual runs are Bold where design is Bold and Normal
  where design is Normal; no simulated bold.
- Mono/Cascadia, MonoStrong, Keycap and Fluent icons keep their dedicated families; the embedded
  Cascadia Mono SemiBold asset/license is unchanged.
- TextBox search has no public `FontVariations` property on its TextPresenter in this build; its
  actual TextBox/TextPresenter remains the shared composite Text stack at 12/17.4 (no axis readback
  is claimed for it).

## Verification snapshot

- Candidate tests: S4 10/10, P2_051 15/15, App 63/63, Host 101/101 (189/189), Unit 64/64,
  State 98/98.
- Real 100% DPI captures: Host and App main 1280×800, PID/screen hash bound.
- 125% DPI: **unverified**; the machine is 96 DPI and no system DPI change or simulated RTB is
  claimed. This remains a blocked verification item for the candidate.
- Page coverage screenshots exist for App states (home, empty waiting, narrow list/detail, web demo);
  only the main Host/App captures are real screen captures, the additional page captures are
  RTB/window renders and are labeled as such.

## Revert

```
git worktree remove --force F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal-variable-preview
git branch -D codex/avaclient-variable-font-preview
```

No main worktree file, production dependency, or branch was changed by this candidate.
