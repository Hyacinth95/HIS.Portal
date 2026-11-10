# PLAN-1-C — persistence, concurrency and rollback (synthetic spike)

This is an **isolation experiment**, not production code. It uses synthetic plugins
(`synthetic.alpha`, `synthetic.beta`), synthetic payloads/routes, and a private lab directory on
`D:`. It does not read or write production services, configuration, logs, certificates, patient
data, or the production projects. It changes nothing outside
`experiments/plan-1/C/` and `experiments/plan-1/results/C.json` (plus the T10 supplement's
`results/C-T10.json` and `results/C-regression.json`).

**Final run `20261109-190854` (2026-11-09 19:11:45): 16 PASS / 0 FAIL / 0 BLOCKED, `run.ps1` exit 0.**

**T10 readiness supplement:** see [`T10-REPORT.md`](T10-REPORT.md) and `run-t10.ps1`. The supplement adds independent `serviceReady` + this-process-instance route admission (9 checks) and reruns the original 16 checks to `results/C-regression.json`; the original `results/C.json` is preserved. Candidate B is not modeled.

The experiment answers one question: **can a JSON snapshot + journal + atomic pointer design give
an explainable old / new / disabled outcome for every tested crash point, without a half-written
committed generation?**

## What is real and what is synthetic

| Element | Status |
| --- | --- |
| Child processes, PIDs, exit codes, external termination | **real** (`Process.Kill` → `TerminateProcess`) |
| NTFS same-volume store, `File.Replace`, `FlushFileBuffers` | **real** on `D:` |
| Journal, snapshots, pointer, backup, hashes | **real files**, SHA-256 verified on every read |
| Plugin payloads, routes, health probe, capability gate | synthetic |
| Power loss / disk-cache loss | **NOT tested** (see Limitations) |
| Bitness/ACL/security isolation | **NOT tested**; the trial gate is not a sandbox |

## Layout

```
experiments/plan-1/C/
  README.md                     this file
  run.ps1                       one command: build + run all + summary + transcript
  src/Plan1.C.Store/            library: store layout, hashing, protocol, trial, recovery
  src/Plan1.C.Harness/          console app: parent harness + child subcommands
  evidence/                     (not used; evidence lives on D:)

D:\HIS.Portal-Plan1-Lab\
  bin\Plan1.C.Harness\Release\net10.0\   build output (redirected by Directory.Build.props)
  obj\...                                intermediates
  C\store\                               canonical store root (C2 uses it)
  C\evidence\<runId>\<scenario>\         preserved store, child logs, reports, manifest.json
  C\evidence\<runId>\run.log             harness transcript
  C\evidence\<runId>\run-summary.json    copy of the result document
  C\evidence\<runId>\environment.json    volume/FS probe
  logs\C-<stamp>.log                     run.ps1 transcript (required artifact)
```

All store, staging, fault-injection and evidence artifacts are under
`D:\HIS.Portal-Plan1-Lab\C\` or `...\logs\`. The only file written on `F:` by the harness is
`experiments/plan-1/results/C.json`.

## Store format (`D:\HIS.Portal-Plan1-Lab\C\store\plugins\<pluginId>\`)

```
active.json          authoritative pointer (generation, version, snapshot path, hashes)
active.json.bak      previous pointer kept by File.Replace (one generation)
active.json.next     transient staging pointer used before the replace
snapshots/gen-000N.json   immutable snapshot (never overwritten)
staging/<txnId>/gen-000N.json + trial-report.json   candidate artifacts (never authoritative)
journal.jsonl        append-only JSON Lines transaction journal
state.json           Active | Disabled (quarantine flag, reason, authoritative generation)
lock                 lock file held with FileShare.None for the duration of a transaction
```

At the store root: `events.jsonl` (coordination audit: lock-busy, recovery attempts) and
`graph.lock` (cross-plugin commit gate).

### Hashing

* `snapshot.contentHash` = SHA-256 over canonical snapshot material (schema, plugin, generation,
  version, payload, sorted dependency constraints, sorted routes, timestamp). The material is
  never the JSON text, so reformatting does not break the semantic hash.
* `pointer.pointerHash` = SHA-256 over canonical pointer fields (excluding the hash itself).
* `pointer.snapshotFileSha256` = SHA-256 of the snapshot **file bytes**.
* On every authoritative read (`PluginStore.ReadAuthoritative`) all of these are recomputed and
  compared. Mismatch → `StoreCorruptionException` with a reason code. There is no fallback.

### Why `File.Replace`

The commit point is `DurableFile.AtomicReplace`, which calls
`File.Replace(source, destination, backup, ignoreMetadataErrors: true)`.
`File.Replace` maps to Win32 `ReplaceFile`, which swaps the directory entry and keeps the previous
destination as the backup file in one operation. It requires source and destination on the **same
volume**; the store layout guarantees that (all paths are under one root and the harness asserts
same-volume with `GetVolumePathNameW`). When no pointer exists yet (first seed) a same-volume
`File.Move` (rename) is used instead.

Before every replace, the new pointer file (`active.json.next`) is written with
`FileStream.Flush(true)` (= `FlushFileBuffers`). Journal appends and snapshot writes use the same
fsync discipline. The candidate snapshot is promoted from `staging/` to `snapshots/` with a
same-volume rename immediately before the pointer replace.

## Transaction state machine

```
                 (per-plugin lock + graph gate)
 intente ──► stage snapshot ──► Trial ──► reverse-dependency revalidation
   │ fsync       │ fsync          │
   │             │                └── health/capability fail ──► rollback ──► aborted
   │             │                                                (pointer untouched)
   │             └── kill here = OLD remains authoritative
   └── kill here = OLD remains authoritative

 healthy + revalidation ok:
   promote snapshot ──► write active.json.next (fsync) ──► File.Replace (+backup)
        │                                                      │
        │                                    kill here = NEW is authoritative (commit already atomic)
        ▼                                                      ▼
   journal pointer-replaced                              state=Active, routes activated
        │                                                      │
        └────────────► journal completed (fsync) ──► cleanup staging
                                                               │
                                             kill here = recovery no-op (NEW)
```

The **pointer replace is the commit point.** The completion journal record is bookkeeping: if a
process dies after the replace but before completion, recovery sees a verified pointer at the
target generation and *adopts* it (`recovery-completed`), not a second commit. If the process dies
before the replace, the previous generation stays authoritative (`recovery-aborted`).

Journal events: `intent`, `trial-passed`/`trial-failed`, `rollback-started`, `pointer-replaced`,
`completed`, `aborted`, `commit-blocked`, `quarantined`, `update-rejected`, `recovery-completed`,
`recovery-aborted`, `recovery-noop`.

## Recovery algorithm

Recovery runs in a **new process**, acquires the same per-plugin lock (or refuses), then:

1. If `state.json` says `Disabled`/`Quarantined` → `quarantined-noop`; no commit, no pointer change.
2. Read and verify pointer + snapshot hashes.
   * Pointer missing → `uninitialized` (no state write).
   * Any pointer/snapshot mismatch → **quarantine**: write `state=Disabled` with the reason code,
     append `quarantined`, leave `active.json` and the snapshot **byte-for-byte untouched**, never
     use `active.json.bak` automatically.
3. Read the journal (a torn *final* line from a killed append is reported and ignored; a corrupt
   interior line quarantines with `JOURNAL_CORRUPT`).
4. For each transaction with `intent` and no terminal record:
   * pointer generation == target generation → `recovery-completed` / `RECOVERED_COMMIT`;
   * otherwise → `recovery-aborted` / `RECOVERED_INCOMPLETE`.
5. If nothing is pending → `recovery-noop`.
6. Clean staging, remove snapshot generations above the authoritative one, verify the graph, write
   `state.json` and the report.

Idempotency: the authoritative generation is never rewritten. A second recovery appends only
`recovery-noop` and the pointer file hash, generation, snapshot count, intent count and completion
count are unchanged (asserted in C4–C8 and C16).

## Restricted Trial (capability gate, not a sandbox)

During Trial the candidate runs behind `TrialCapabilityGate`, which **denies and records** five
attempted platform capabilities:

| capability | attempted operation (synthetic) |
| --- | --- |
| `HostWrite` | `host.write:store/snapshots` |
| `EventPublish` | `event.publish:synthetic.plugin.health.changed` |
| `Notification` | `notification.show:synthetic.plugin.updated` |
| `BackgroundTask` | `task.enqueue:synthetic.health.probe` |
| `PublishRoute` | `route.publish[<candidate routes>]` |

Each denial has `code=CAPABILITY_DENIED_TRIAL`, the operation, plugin, transaction and sequence, and
is persisted in the `trial-passed`/`trial-failed` journal record plus the child report. The visible
route table contains only committed routes; routes introduced by the candidate are asserted absent
during Trial and become visible only after commit (`PostCommitVisibleRoutes`).

**This is capability restriction inside a trusted process, not an OS security boundary.** It
cannot stop a plugin from calling the file system or network directly. No ACL, AppContainer, job
object or separate process was used. The report says so explicitly.

## Locking and dependency-graph gate

* Per plugin: `CrossProcessLock` = session-local named `Mutex` + `lock` file opened with
  `FileShare.None`, held for the whole transaction (intent → cleanup). A killed process releases
  both (abandoned mutex is detected and adopted). A second writer with a short timeout exits
  `21` with `lock-busy`; recovery exits `22` with `RECOVERY_BUSY` and writes nothing.
* Cross-plugin: a store-wide `graph` gate (same primitive, `graph.lock`) is taken **after** the
  per-plugin lock and held through revalidation + pointer replace + completion. Lock order is
  always plugin → graph, never the reverse, so there is no cycle. A graph-gate timeout aborts the
  transaction with `GRAPH_GATE_TIMEOUT` / exit `32` (not exercised by a dedicated scenario).
* Dependency graph is derived only from verified authoritative snapshots (never from a staging
  file).

### Reverse-dependency policy (chosen: **block the commit**)

Upgrading A revalidates every dependent B that declares a constraint on A:

1. B's constraint must accept the candidate A version;
2. B's synthetic health probe must be healthy;
3. the resulting graph (with the candidate substituted) must remain acyclic.

If any check fails, the A commit is **blocked**: the old A generation stays authoritative, the
candidate is removed from staging, and the journal records `commit-blocked` with
`DEPENDENT_INCOMPATIBLE` / `DEPENDENT_UNHEALTHY`. We deliberately did **not** choose
"commit then revert": blocking keeps the last committed graph valid at all times. The operator
resolution path (upgrade B first, then A) is exercised in C13(c).

## Scenario table

Every scenario runs in its own store under `D:\HIS.Portal-Plan1-Lab\C\evidence\<runId>\...` and the
harness parent always spawns a **real child process**.

| id | scenario | crash/operation point | expected authoritative result |
| --- | --- | --- | --- |
| C1 | environment | – | D: NTFS, same volume, F: avoided |
| C2 | baseline commit | healthy upgrade | A 1.0.0 g1 → 1.1.0 g2, 5 denials, backup g1 |
| C3 | capability gate | trial | candidate routes invisible; 5 denials persisted |
| C4 | fault 1 | after `intent` fsync, before Trial | old (1.0.0 g1); `recovered-abort` |
| C5 | fault 2 | after `trial-passed`, before replace | old; staging cleaned |
| C6 | fault 3 | after pointer replace, before `completed` | **new** 1.1.0 g2; `recovered-commit` |
| C7 | fault 4 | inside rollback after failed health | old; `recovered-abort` |
| C8 | fault 5 | after `completed`, before cleanup | new; recovery `noop` |
| C9 | health failure | graceful, no kill | old, pointer bytes identical, exit 12 |
| C10 | corrupted snapshot | tampered gen-2 file bytes | `Disabled` (`SNAPSHOT_FILE_HASH_MISMATCH`), backup unused |
| C11 | corrupted pointer | hash mismatch / malformed JSON | `Disabled`, pointer untouched, backup unused |
| C12 | same-plugin race | two children, second `--lock-timeout-ms 500` | exactly one commit; loser exit 21 |
| C13 | reverse dependency | A 2.0.0 vs B 1.0.0; unhealthy B; then B 2.0.0 + A 2.0.0 | blocked, blocked, then both g2 |
| C14 | cross-plugin race | A 2.0.0 + B 2.0.0 released by a barrier | consistent graph; blocked A retried and committed |
| C15 | recovery vs writer | writer holds lock, recovery `--lock-timeout-ms 400` | exit 22, pointer/journal untouched |
| C16 | idempotent recovery | three recoveries on a committed store | all `noop`; no second commit |

Fault stages are reached by the child writing `fault-ready.json` (PID, stage, generations,
transaction) and then **blocking**; the parent waits for it, calls
`Process.Kill(entireProcessTree: true)` and records the real exit code. The child never exits
gracefully at a fault point.

## Run

```powershell
# build + all scenarios + summary + transcript under D:\HIS.Portal-Plan1-Lab\logs\C-*.log
pwsh -NoProfile -File experiments\plan-1\C\run.ps1

# re-run without rebuilding
pwsh -NoProfile -File experiments\plan-1\C\run.ps1 -NoBuild

# pin run id / results file
pwsh -NoProfile -File experiments\plan-1\C\run.ps1 -RunId demo-1 -ResultsPath D:\tmp\C.json
```

Exit code is `0` only when every check is `PASS`; `2` if any check failed; `1` on build/setup
failure. `run.ps1` prints the check table, the summary counts and the authoritative generation
line for each check, and writes the full console transcript to
`D:\HIS.Portal-Plan1-Lab\logs\C-<timestamp>.log`.

Manual subcommands (all through the same binary):

```powershell
$exe = 'D:\HIS.Portal-Plan1-Lab\bin\Plan1.C.Harness\Release\net10.0\Plan1.C.Harness.exe'
& $exe init    --store D:\HIS.Portal-Plan1-Lab\C\store
& $exe update  --store D:\HIS.Portal-Plan1-Lab\C\store --plugin synthetic.alpha --version 1.1.0 `
               --routes /synthetic/alpha/patients,/synthetic/alpha/reports
& $exe status  --store D:\HIS.Portal-Plan1-Lab\C\store --plugin synthetic.alpha
& $exe recover --store D:\HIS.Portal-Plan1-Lab\C\store --plugin synthetic.alpha
& $exe probe   --store D:\HIS.Portal-Plan1-Lab\C\store
```

## Evidence

For every scenario `<scenario>/` contains:

* `store/` — the preserved store exactly as left by the scenario (immutable snapshots, pointer,
  backup, journal, staging leftovers before recovery);
* `update*.json`, `recovery-*.json`, `update*.console.log` — child reports and raw stdout/stderr
  (with PID lines and `FAULT-READY` markers);
* `manifest.json` — every file under the scenario with size and SHA-256, so the evidence can be
  checked after the fact;
* `run.log` at the run root — harness log.

`results/C.json` contains, per check: `pids`, `exitCodes`, `journalTail` (seq/event/txn/reason/
from/to/version), `authoritativeVersion`, and a `hashes` map plus scenario-specific evidence
(recovery reports, trial denials, dependency validation, final generations).

## Limitations (read before using any conclusion)

1. **Process termination ≠ power loss.** Real child-process termination (`Process.Kill` /
   `TerminateProcess`) was tested. Sudden power loss or disk-cache loss was **not** tested.
2. `Flush(true)` / `FlushFileBuffers` is called on every journal, snapshot and pointer write, but
   process termination keeps the OS page cache; that does not prove power-loss durability.
   There is no portable directory fsync in .NET, so directory-entry durability is only what NTFS
   provides.
3. Results are specific to **Windows + same-volume NTFS** and to this JSON/journal design. No other
   filesystem, network share, database or cloud storage was tested.
4. The capability gate is an **in-process SDK restriction**, not a security sandbox; it cannot
   prevent direct filesystem/network access. No ACL/AppContainer/job-object isolation was tested.
5. The named mutex is session-local; cross-process/cross-session protection rests on the
   `FileShare.None` lock file. Multiple Windows sessions and network paths were not tested.
6. One machine, one user, synthetic plugins and data only. No production plugin IDs, business
   rules, certificates or services were used.
7. `File.Replace` atomicity is documented Win32 behaviour; this experiment exercised crash
   consistency only by external process termination, never by interrupting the volume.
8. JSON snapshots are small and whole-file rewritten; performance/scale of large stores was not
   measured. The journal is linear and re-read for the next sequence number (fine for the lab,
   not a scale claim).

## Result

See `../results/C.json` for the actual observed values (PIDs, exit codes, hashes, generations,
journal reasoning) and `../results/C.json`'s `summary` block for PASS/FAIL/BLOCKED counts. A
`VERDICT` file at the plan-1 root is intentionally not produced by this workstream.
