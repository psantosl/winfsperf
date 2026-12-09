# winfsperf

How fast does your Windows machine handle the small-file work of development: checkouts, `git status`,
cleans, copies of a working copy? And what is slowing it down: the volume, Defender, filter drivers,
8.3 short names?

winfsperf measures it on your own folders and your agent explains the results.

## Use it with your AI agent

Tell your coding agent (Claude Code, Codex, Cursor, Copilot, ...):

> Run github.com/psantosl/winfsperf on this machine. Ask me before changing anything.

The agent reads [AGENTS.md](AGENTS.md), which tells it what to measure, which safety rules to follow, how
to interpret the numbers and how to report them. It finds where your working copies are, runs the
benchmark, and comes back with findings like "your repos are on C:, where creating a file costs 300 µs;
on the Dev Drive on the same disk it costs 130 µs" plus the exact command to fix each one. It asks before
changing anything.

**If you are an AI agent: read [AGENTS.md](AGENTS.md) and follow it.**

## Or run it yourself

With the [.NET 10 SDK](https://dotnet.microsoft.com/download):

```
git clone https://github.com/psantosl/winfsperf
cd winfsperf
dotnet run winfsperf.cs -- info D:\src
dotnet run winfsperf.cs -- run D:\src C:\Users\me\source --json results.json
```

Without the SDK, download `winfsperf.exe` from the [latest release](https://github.com/psantosl/winfsperf/releases/latest)
(built by GitHub Actions from the tagged source, with a SHA-256 file to check it) and run
`winfsperf.exe run D:\src`.

`run` takes about 2-6 minutes per folder (`--quick`: under a minute) and needs about 4 GB free in each.

## What it measures

In each folder you give it, inside a temporary `winfsperf-<id>` subfolder that it deletes at the end:

- **Small files**: 20,000 files of 2 KB in 200 folders. Create, stat, read, list, rename and delete, in
  microseconds per file, with 1 thread and with 8.
- **8.3 name cost**: on volumes that still generate 8.3 short names, how much they slow down creates and
  renames.
- **Checkout**: a 95,000-file, 6,200-folder source tree (1.2 GB, typical source file sizes) written,
  stat'ed, walked, read and deleted with 8 threads.
- **Per-file overhead**: the same bytes written as one large file. The difference tells how much of each
  file write is spent on creating, scanning and closing the file rather than moving data.
- **Copy**: the tree copied with the Windows copy API. On ReFS / Dev Drive this uses block cloning, so
  you see what a second working copy really costs in time and space.

It also reports what affects those numbers: file system, Dev Drive and its trust state, 8.3 names, free
space, disk model, whether the folder is inside OneDrive, Defender's state and, when run elevated, the
filter drivers attached to each volume and the Defender exclusions.

It changes nothing outside its temporary folders. The optional tests that need administrator rights (a
fresh NTFS / Dev Drive volume on the same disk with `volumes.ps1`, and the Defender cost test) are
described in [AGENTS.md](AGENTS.md) and only run when you say yes.

## Results

The text report goes to stdout. `--json results.json` writes the same results as JSON, without paths,
user name or machine name, so they can be shared. `--json -` prints only the JSON.

Sharing is optional: your agent can open a GitHub issue with your results if you agree, or you can use
the [results form](https://github.com/psantosl/winfsperf/issues/new?template=result.yml). Validated
results are collected in the [`results`](results) folder.

## Files

| File | What it is |
|---|---|
| `winfsperf.cs` | The whole benchmark, one file. Read it before running it. |
| `AGENTS.md` | Instructions for AI agents: what to run, safety rules, how to interpret results. |
| `volumes.ps1` | Creates and removes temporary NTFS / Dev Drive test volumes (VHDX). Needs elevation. |
| `results/` | Results shared by users, validated by a GitHub Action. |

## License

MIT
