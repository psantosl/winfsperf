# winfsperf: instructions for AI agents

You were asked to run winfsperf for the user. Follow this file. The goal is to find out, with numbers
measured on this machine, where the user's working copies (source trees, repositories) are slow for
small-file work, why, and what would fix it.

winfsperf measures file-system operations, not builds. Builds are usually limited by CPU, so never
promise that a change will make a build faster. When you recommend a change, also recommend timing the
user's real build or checkout before and after.

## Rules

1. **Ask before changing anything on the system**, one change at a time. Say what the change does, why,
   and how to undo it. Running winfsperf itself needs no permission: it only writes inside a temporary
   `winfsperf-<id>` subfolder of each folder it tests, and deletes it.
2. **Never disable Microsoft Defender or real-time protection.** Exclusions are suggestions for the user
   to decide on, never applied silently, and only for tools the user trusts.
3. **Read `winfsperf.cs` before running it** and run it unmodified. Results are tied to the file's hash.
4. **Always check exit codes and keep stderr.** Never redirect output to `NUL` or `/dev/null`.
5. **Clean up** anything you create (test volumes, clones, result files the user doesn't want), also
   when a step fails.
6. **Never post results anywhere** unless the user explicitly agrees after seeing exactly what would be
   posted (see "Sharing results").
7. Compare this machine's locations with each other. Don't compare with other people's numbers or other
   operating systems.

## 1. Get the tool

Clone the repository into a temporary folder (or download `winfsperf.cs` from it):

```
git clone --depth 1 https://github.com/psantosl/winfsperf
```

Check for the .NET 10 SDK with `dotnet --version`. If it is 10.0 or later, run from source:

```
dotnet run winfsperf.cs -- <command>
```

The first run compiles the file (about 10-20 seconds); later runs start immediately. The file enables
compiler optimizations itself, and winfsperf refuses to run if they are off.

If there is no .NET 10 SDK, either ask the user to install it (`winget install Microsoft.DotNet.SDK.10`)
or use `winfsperf.exe` from the latest GitHub release. The release is built by GitHub Actions from the
tagged source; verify the download against the release's `winfsperf.exe.sha256` before running it. The
exe takes the same arguments: `winfsperf.exe <command>`.

## 2. Choose what to measure

Find out where the user keeps working copies. Ask, or look for folders containing `.git`, `.p4config`,
`.plastic`, `.hg` or `.svn` in the usual places (the user profile, `C:\src`, `C:\dev`, other drive roots).
Then pick up to 3 folders, each on a different volume:

- the volume that holds most of the user's working copies
- the system drive (`C:`), if it is not already the first
- any Dev Drive (`fsutil devdrv query X:` reports it; `info` also shows it)

Run `info` on them first. It is quick and changes nothing:

```
dotnet run winfsperf.cs -- info D:\src C:\Users\me\source
```

Each folder needs about 4 GB free for `run` (1 GB with `--quick`). Tell the user a full run takes about
2-6 minutes per folder, and offer `--quick` (under a minute per folder) if they are in a hurry.

## 3. Run

```
dotnet run winfsperf.cs -- run D:\src C:\Users\me\source --json results.json
```

The text report goes to stdout, progress to stderr, and the JSON file contains the same results without
any paths, user name or machine name. Exit codes: 0 ok, 1 error, 2 bad arguments, 3 a test failed (the
other results are still valid), 130 cancelled.

What it measures in each folder:

| Test | What it does | Fields in the JSON |
|---|---|---|
| Small files | 20,000 files of 2 KB in 200 folders: create, stat, read, list, rename, delete, with 1 thread and with 8 | `small_files[].us_per_file` |
| 8.3 name cost | Only when the volume generates 8.3 short names: create and rename with long names vs 8.3-compatible names | `short_name_cost` |
| Checkout | A 95,000-file, 6,200-folder source tree (1.2 GB, typical source file sizes): write all, stat, walk, read, delete, with 8 threads | `checkout.seconds` |
| Large-file yardstick | The same bytes written as one file | `checkout.large_file_mb_per_s`, `write_us_per_file`, `data_us_per_file`, `overhead_share` |
| Copy | The whole tree copied with the Windows copy API (which uses block cloning on ReFS / Dev Drive) | `checkout.copy` |

## 4. Optional deeper tests (each needs the user's yes, and an elevated shell)

If the shell is elevated, `info` and `run` also list the file-system filter drivers on each volume and
the Defender exclusions. If it is not elevated, tell the user which findings are missing (filters,
whether Defender excludes the folder) and offer to continue anyway.

**A. Fresh volume on the same disk.** Shows how fast this disk is without the system drive's filters
and history. `volumes.ps1` creates a dynamic VHDX (64 GB maximum, grows only as used, needs 8 GB free on
C:) under `%LOCALAPPDATA%\winfsperf\volumes`, formats it and prints its drive letter:

```
powershell -ExecutionPolicy Bypass -File volumes.ps1 create -Kind ntfs
powershell -ExecutionPolicy Bypass -File volumes.ps1 create -Kind devdrive
dotnet run winfsperf.cs -- run X:\ Y:\ --json fresh.json
powershell -ExecutionPolicy Bypass -File volumes.ps1 remove
```

Always run `remove` afterwards, also after failures. `volumes.ps1 list` shows anything left over.

**B. Defender cost.** Shows how much real-time scanning costs on each folder. `run` prints the path of
its own process ("this process"). Add a process exclusion for exactly that path, measure again with a
label, then remove the exclusion:

```
Add-MpPreference -ExclusionProcess "<this process path>"
dotnet run winfsperf.cs -- run D:\src --label excluded --json excluded.json
Remove-MpPreference -ExclusionProcess "<this process path>"
```

Confirm the removal with `(Get-MpPreference).ExclusionProcess`. Compare `excluded.json` with the first
run of the same folder.

## 5. Interpret

Use these rules. Quote the numbers that support each finding.

- **Per-file overhead.** `checkout.overhead_share` is the part of each file write that is not moving
  bytes. If it is 0.7 or more and `write_us_per_file` is 250 or more, something intercepts every file
  create or close: usually Defender scanning, sometimes another filter (backup, sync, EDR). Check the
  filters list and the Defender test before blaming the disk.
- **Slow first reads.** If `read` in `small_files` or `checkout.seconds.read` is much slower on one
  location than on another on the same disk, the files are probably being scanned when first opened after
  being written.
- **Same disk, different speed.** Locations with the same `disk_model` that differ by 2x or more differ
  because of configuration (filters, 8.3 names, Defender), not hardware. A fresh volume (test A) shows what
  the disk can do.
- **8.3 names.** If `short_name_cost.create_extra` or `rename_extra` is above 0.10, suggest disabling
  8.3 name creation on that volume: `fsutil 8dot3name set X: 1` (elevated). It only affects files
  created afterwards. On the system drive, mention that some old installers rely on short names.
- **Working copies on C:.** If the user's working copies are on the system drive and another volume on
  the same disk is much faster, suggest moving them, ideally to a Dev Drive (Settings > System > Storage >
  Disks & volumes > Create Dev Drive; a VHDX file is fine).
- **OneDrive.** If `under_onedrive` is true, the working copy is inside a synced folder: every file
  written is queued for upload. Suggest moving it.
- **Defender.** If test B shows a large difference, suggest process exclusions for the user's trusted
  development tools (for example `git.exe`, the compiler, the package manager), and explain the trade-off:
  files those processes create are not scanned. On a trusted Dev Drive, Defender already runs in
  performance mode.
- **Copies.** On ReFS, `checkout.copy` shows what a second working copy costs. Block cloning makes large
  files nearly free, but every file is still created again, so time and some space still grow with the
  number of files. Use `robocopy` or Explorer to copy on a Dev Drive; Git Bash `cp` does not clone.
- **Threads.** If 8 threads are much faster than 1 for creates, suggest `git config --global
  checkout.workers 0` for faster git checkouts.

## 6. Report to the user

Keep it short:

1. One table: each location (role, file system) with create, stat, rename and delete µs per file (1 and
   8 threads), checkout seconds, overhead share and copy seconds.
2. Up to 5 findings, most valuable first. Each: the evidence (numbers), the exact command or step to fix
   it, how to undo it, and what it should improve (checkout, status, clean, copies), not "builds".
3. Offer to apply a fix (asking for each one) and to measure again afterwards with `--label after`.
4. Ask whether the user wants to share the anonymous results.

## Sharing results (optional)

Results help others see what is normal. Only with the user's explicit agreement:

1. Show the user the JSON file you would share. It has no paths, user name or machine name; check that
   it contains nothing they consider private.
2. Say it will be posted publicly, as a GitHub issue under their own GitHub account.
3. If they agree and `gh` is installed and logged in, write a file `issue.md` with one line describing
   the machine, then the JSON in a ```json fenced block, and run:

```
gh issue create --repo psantosl/winfsperf --title "results: <cpu>, <file systems tested>" --body-file issue.md
```

Without `gh`, give the user the link https://github.com/psantosl/winfsperf/issues/new?template=result.yml
and the JSON to paste. The title must start with `results:`. A GitHub Action validates each result, replies
on the issue and adds valid results to the `results` folder. If it reports a problem, show it to the user.
