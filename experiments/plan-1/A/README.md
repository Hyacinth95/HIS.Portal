# PLAN-1-A — Avalonia UI / ALC / page-lifecycle isolation spike

Technical spike for the HIS.Portal PLAN-1 experiment (workstream **A**). It is **not production
code**, it is not referenced by any production project, and its result is evidence for a review,
not an approved SDK.

## What this spike actually verifies

1. A **real Win32 desktop window** (Avalonia 12.1.2, `UsePlatformDetect`,
   `StartWithClassicDesktopLifetime`) hosts a `TabControl`; the evidence records the OS session id,
   the `HWND`, and `IsWindowVisible`/`GetWindowThreadProcessId`/`GetWindowRect` from `user32.dll`.
2. A plugin loaded through `Assembly.LoadFrom` into the **default** ALC shares the **same**
   `IPluginPageFactory` `Type` object and the same Avalonia `Control` types as the host.
3. Two plugins with the **same private dependency simple name** (`Plan1.PrivateDep`) but different
   `AssemblyVersion`s (`1.0.0.0` / `2.0.0.0`) load **simultaneously** in two collectible ALCs, each
   resolving its own copy; Avalonia and the contract stay shared from the default ALC.
4. Plugin `Control`s are mounted into the real `TabControl` visual tree, observed attached
   (`TopLevel.GetTopLevel(control) == window`) while their tab is selected, and observed detached
   after their tab is removed.
5. A collectible ALC can be unloaded and collected after the tab is removed, the plugin is released,
   and all references are dropped — demonstrated with `WeakReference` to the plugin instance, the
   plugin assembly and the ALC. A deliberate host event-bus reference keeps the ALC alive until it
   is removed (the counterexample).
6. A host-side page state model keeps **lifecycle / visibility / edit state** separate: dirty blocks
   switch and immediate close, a failed `SaveAsync` keeps the tab open with `SaveFailed` and the
   draft, retry success clears dirty, and a user-cancel close changes nothing.
7. Background-task, callback/event-subscription and native-resource **leases** block
   `CanStopAsync` / close / switch until every lease is released one at a time.
8. The three navigation entry points (menu command, external activation, session restore) all call
   the **same** `TryActivate(pluginId, source)` policy and are denied with the source recorded,
   then allowed after cleanup.

## Exact commands

```powershell
# one command: restore -> build deps v1/v2 -> build plugins -> build host -> stage -> run -> results
pwsh -NoProfile -File .\experiments\plan-1\A\run.ps1

# other configurations / reuse an existing build
pwsh -NoProfile -File .\experiments\plan-1\A\run.ps1 -Configuration Debug
pwsh -NoProfile -File .\experiments\plan-1\A\run.ps1 -SkipBuild
```

`run.ps1` exits with the host exit code (`0` = every check PASS). It is re-runnable: it clears and
re-stages the two plugin bundles and overwrites `results/A.json`.

## Expected result

`exit code 0`, `summary.pass = 8`, `fail = 0`, `blocked = 0`, and these headline values:

| check | expected observed value |
| --- | --- |
| DESKTOP-HOST | `sessionId` = current Windows session, non-zero `hwnd`, `win32IsWindowVisible = true`, `win32OwnerProcessId` = host pid, `tabControlAttachedToWindow = true` |
| TYPE-IDENTITY-DEFAULT | `contractInterfaceSameTypeObjectAsHost = true`, `pluginAlcIsDefault = true`, `v2IdentityCollisionObserved = true` (v2 request collapses onto v1 or throws — both are recorded, never hidden) |
| TWO-PLUGIN-VERSIONS | alpha `Plan1.PrivateDep, Version=1.0.0.0`, beta `Plan1.PrivateDep, Version=2.0.0.0`, distinct ALC names, distinct assembly objects, Avalonia in the default ALC |
| TAB-MOUNT-REMOVE | `visualRootType = Avalonia.Controls.Window` while selected, `visualRootType = null` after removal, tab count back to 0 |
| UNLOAD | normal probe: `pageWeakAlive/assemblyWeakAlive/contextWeakAlive = false`; counterexample: all `true` while the host bus holds the page, then all `false` after `HostEventBus.Clear()` |
| PAGE-STATE-AND-SAVE | `DIRTY_BLOCKS_SWITCH` / `DIRTY_REQUIRES_SAVE`, `SaveFailed` + `IsDirty = true` + identical draft hash after failure, `Saved` + clean after retry, `UserCancelled` with unchanged state |
| LEASES | 3 lease kinds held -> `LEASE_BLOCKED`; still blocked after one release and after two; allowed after the third |
| ENTRY-POINTS | 3 denied decisions with distinct `source`/`reason` and both dirty+lease blockers, then all 3 allowed after save + lease release |

## Where the evidence is

* `experiments/plan-1/results/A.json` — final result (required shape, plus artifact paths).
* `D:\HIS.Portal-Plan1-Lab\A\artifacts\A-host-evidence.json` — raw host JSON.
* `D:\HIS.Portal-Plan1-Lab\A\artifacts\A-host-stdout-*.txt` / `A-host-stderr-*.txt` — raw host streams.
* `D:\HIS.Portal-Plan1-Lab\logs\A-*.log` — full build + run transcript.
* `D:\HIS.Portal-Plan1-Lab\A\plugins\alpha|beta` — the staged bundles, each with **its own**
  `Plan1.PrivateDep.dll` (v1 / v2 verified by `run.ps1` before the host starts).

Everything generated (obj, bin, nuget cache, bundles, logs) lives under
`D:\HIS.Portal-Plan1-Lab`. The only files written under `F:` are this README, the small
`A/artifacts/A-host-evidence.json` copy and `results/A.json`.

## Layout

```
A/
  Plan1.A.Contracts/        neutral UI contract + page state model + lease registry (Avalonia only)
  Plan1.PrivateDep.V1/      AssemblyName=Plan1.PrivateDep, Version=1.0.0.0, behaviour v1
  Plan1.PrivateDep.V2/      AssemblyName=Plan1.PrivateDep, Version=2.0.0.0, behaviour v2
  Plan1.Plugin.Alpha/       class library; <Reference>/HintPath to the V1 DLL (Private=true)
  Plan1.Plugin.Beta/        class library; <Reference>/HintPath to the V2 DLL (Private=true)
  Plan1.A.Host/             WinExe, Avalonia 12.1.2 desktop, runs all checks on the UI thread
  run.ps1                   restore -> build -> stage -> run -> results/A.json
  README.md                 this file
```

The two `Plan1.PrivateDep` builds are **separate projects with separate outputs**; neither is a
`ProjectReference` of a plugin. That is the whole point: a project reference would unify the
identity at build time.

`A\_probe\` and `A\_theme_probe\` are throwaway scratch probes from the environment/theme
investigation. `run.ps1` never builds or references them (it lists its six projects explicitly), so
they cannot interfere with the recorded result.

## Implementation notes (important if you touch this spike)

* Avalonia 12 removed the public `GetVisualRoot()` helper and made `Visual.VisualRoot` protected.
  The supported equivalent used here is `TopLevel.GetTopLevel(visual)` (see
  `VisualTreeCompat.GetVisualRootCompat`). It returns the containing `TopLevel` (the `Window`) or
  `null` when detached.
* A desktop Avalonia app needs a control theme. Without `Styles.Add(new FluentTheme())` the
  `TabControl` has no template, selected `TabItem` content is never realized into the visual tree,
  and mount evidence would be a false negative. The host therefore references
  `Avalonia.Themes.Fluent` **12.1.2**, matching the Avalonia core version. That theme package was not
  present in the read-only `F:` archive, so the first restore fetched it from official nuget.org and
  cached it under `D:\HIS.Portal-Plan1-Lab\nuget-cache`; later restores use that cache. If a fresh
  offline machine only has the archive, `Avalonia.Themes.Fluent` 12.0.3 (present in the archive) is
  the fallback and would introduce a 12.0.3 theme / 12.1.2 core version skew — acceptable for a
  desktop spike but recorded here because the recorded run used the matched 12.1.2 package.
* Shared-assembly policy: `Plan1.A.Contracts`, `Avalonia*`, `SkiaSharp*`, `HarfBuzzSharp*`,
  `MicroCom*`, `Tmds.*`, `System*`, `Microsoft.*`, `netstandard`, `mscorlib`, `WindowsBase` resolve
  from the default ALC (plugin ALC `Load` returns `null`). Everything else is resolved from the
  plugin bundle, using `AssemblyDependencyResolver` first and a bundle-directory probe second. The
  directory probe matters because a raw `<Reference>` DLL is not listed in `deps.json`, and falling
  back to the default ALC would silently hand beta the v1 dependency.
* The lease scenario runs **before** the page-state scenario. The plugin page owns a real
  background-task lease and a native-resource lease from creation, so "dirty alone blocks" can only
  be observed on a lease-free page; the lease scenario uses those genuine plugin-owned leases. The
  JSON still lists checks in id order (`DESKTOP-HOST`, `TYPE-IDENTITY-DEFAULT`,
  `TWO-PLUGIN-VERSIONS`, `TAB-MOUNT-REMOVE`, `UNLOAD`, `PAGE-STATE-AND-SAVE`, `LEASES`,
  `ENTRY-POINTS`).
* Deny decisions evaluate **all** blockers: a dirty page that also holds leases reports
  `DIRTY_AND_LEASE_BLOCKED` with the full lease summary, so neither fact is masked.

## Limitations — read before quoting this spike

1. **ALC is not a security sandbox.** `AssemblyLoadContext` isolates assembly loading, unloading and
   type identity. Plugin code still runs in-process with full trust: it can read/write files, open
   sockets, enumerate the OS, and call Win32 APIs directly. Nothing here isolates or authorises
   plugin behaviour.
2. **The default ALC cannot unload** and cannot host two versions of one simple assembly name. This
   spike demonstrates that limitation (the v2 `Assembly.LoadFrom` collapses onto v1 or throws); it
   does not remove it.
3. **Unload requires zero surviving references.** One static field, event-bus entry, timer, cached
   delegate or background thread keeps the entire collectible context alive. The counterexample is
   deliberately included and must not be "fixed" by weakening the assertion.
4. Native-resource leases are **synthetic markers**; no real OS handle, certificate store, patient
   data, production configuration or production service is touched anywhere in this workstream.
5. Background work is a synthetic 25/40 ms polling loop; save/draft persistence is simulated in
   memory. "No draft loss" is proven with a SHA-256 of a synthetic JSON draft, not real storage.
6. The three entry points are simulated in-process calls to the same policy. No menu, shell
   activation, route table or session-restore integration exists.
7. Only the **Win32 desktop** backend is exercised. `Avalonia.Headless` is not used: a headless run
   has no `HWND`, `TryGetPlatformHandle` returns a headless handle, `IsWindowVisible` is false, and
   visual-tree attach/detach would not be desktop evidence.
8. A `TabControl` presents one selected content at a time. The check records each plugin control as
   attached while its own tab is selected and detached after removal; it does not claim both
   controls are attached simultaneously.
9. This spike does not decide D1–D12 policy, does not freeze a production SDK ABI, and its contracts
   must be reviewed separately before any production use.
