#:property Optimize=true
#:property PublishAot=false
#:property AllowUnsafeBlocks=true
#:property InvariantGlobalization=true
#:property AssemblyName=winfsperf

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
return App.Run(args);

static class App
{
    public const string Version = "1.0.0";
    public const int Schema = 1;

    public static int Run(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("winfsperf: this tool measures Windows file systems and only runs on Windows");
            return 1;
        }

        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine($"winfsperf: {e.Message}");
            Console.Error.WriteLine();
            Console.Error.WriteLine(Options.Usage);
            return 2;
        }

        if (options.Command == "help")
        {
            Console.WriteLine(Options.Usage);
            return 0;
        }

        var tool = ToolInfo.Inspect();
        if (options.Command == "version")
        {
            Console.WriteLine($"winfsperf {Version} ({tool.Build}, {(tool.Optimized ? "optimized" : "NOT optimized")}, .NET {Environment.Version})");
            if (tool.SourceSha256 is not null) Console.WriteLine($"source sha256 {tool.SourceSha256}");
            return 0;
        }

        if (!tool.Optimized)
        {
            Console.Error.WriteLine("winfsperf: this build has JIT optimizations disabled, so its numbers would not be comparable.");
            Console.Error.WriteLine("winfsperf: run it unmodified with 'dotnet run winfsperf.cs -- ...' (the file enables optimizations) or use the release winfsperf.exe.");
            return 1;
        }
        if (Debugger.IsAttached)
        {
            Console.Error.WriteLine("winfsperf: a debugger is attached; detach it before measuring.");
            return 1;
        }

        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            if (!cancel.IsCancellationRequested) Log.Write("cancelling, removing test files...");
            cancel.Cancel();
        };

        Log.Write($"winfsperf {Version} ({tool.Build})");
        var host = HostInfo.Inspect();
        var locations = new List<Location>();
        foreach (var path in options.Paths)
        {
            var full = Path.GetFullPath(path);
            if (!Directory.Exists(full))
            {
                Console.Error.WriteLine($"winfsperf: {full} does not exist or is not a folder");
                return 2;
            }
            locations.Add(Location.Inspect(full, host, (char)('A' + locations.Count)));
        }
        if (locations.Count == 0 && options.Command == "info")
            locations.Add(Location.Inspect(Path.GetPathRoot(Environment.SystemDirectory)!, host, 'A'));

        var run = new RunResult(tool, host, locations, options.Label, options.Quick, options.Threads, options.Copy);
        var exit = 0;
        if (options.Command == "run")
        {
            foreach (var location in locations)
            {
                if (cancel.IsCancellationRequested) break;
                Bench.Measure(location, options, cancel.Token);
            }
            if (cancel.IsCancellationRequested) exit = 130;
            else if (locations.Any(l => l.Errors.Count > 0)) exit = 3;
        }

        var json = Json.Build(run, options.Command).ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        if (options.JsonPath == "-")
        {
            Console.Out.WriteLine(json);
        }
        else
        {
            Console.Out.Write(Report.Text(run, options.Command));
            if (options.JsonPath is not null)
            {
                var target = Path.GetFullPath(options.JsonPath);
                File.WriteAllText(target, json + Environment.NewLine, new UTF8Encoding(false));
                Log.Write($"results written to {target}");
            }
        }
        return exit;
    }
}

sealed record Options(string Command, List<string> Paths, bool Quick, string? Label, string? JsonPath, int Threads, bool Copy)
{
    public const string Usage = """
        winfsperf: measures how fast this machine handles the small-file work of development
        (checkout, status, clean, copies) on the folders you choose, and nothing else.

        usage:
          winfsperf info [folder...] [--json <file>|-]
          winfsperf run <folder> [folder...] [--quick] [--label <text>] [--threads <n>] [--no-copy] [--json <file>|-]
          winfsperf version

        run:
          Each folder gets a temporary subfolder named winfsperf-<id> that is deleted at the end,
          also on Ctrl+C. Needs about 4 GB free per folder (1 GB with --quick).
          Takes about 2-6 minutes per folder (under a minute with --quick).
          Nothing outside that subfolder is changed.

          --quick        smaller workloads
          --label <t>    tag stored with the results, e.g. scanning or excluded
          --threads <n>  threads for the parallel tests (default 8)
          --no-copy      skip the copy test
          --json <file>  also write results as JSON (no paths, user or machine names in it)
          --json -       print only the JSON to stdout

        from source (.NET 10 SDK): dotnet run winfsperf.cs -- run D:\src --json results.json
        exit codes: 0 ok, 1 error, 2 bad arguments, 3 a test failed (other results kept), 130 cancelled
        """;

    public static Options Parse(string[] args)
    {
        if (args.Length == 0) return new("help", [], false, null, null, 8, true);
        var command = args[0].ToLowerInvariant() switch
        {
            "info" => "info",
            "run" => "run",
            "version" or "--version" or "-v" => "version",
            "help" or "--help" or "-h" or "-?" or "/?" => "help",
            var other => throw new ArgumentException($"unknown command '{other}'"),
        };
        var paths = new List<string>();
        var quick = false;
        var copy = true;
        string? label = null;
        string? json = null;
        var threads = 8;
        for (var i = 1; i < args.Length; i++)
        {
            var a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{a} needs a value");
            switch (a.ToLowerInvariant())
            {
                case "--quick": quick = true; break;
                case "--no-copy": copy = false; break;
                case "--label": label = Next(); break;
                case "--json": json = Next(); break;
                case "--threads":
                    if (!int.TryParse(Next(), out threads) || threads < 1 || threads > 64) throw new ArgumentException("--threads must be between 1 and 64");
                    break;
                default:
                    if (a.StartsWith("--")) throw new ArgumentException($"unknown option '{a}'");
                    paths.Add(a);
                    break;
            }
        }
        if (command == "run" && paths.Count == 0) throw new ArgumentException("run needs at least one folder");
        if (label is { Length: > 40 }) throw new ArgumentException("--label must be 40 characters or less");
        return new(command, paths, quick, label, json, threads, copy);
    }
}

static class Log
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        lock (Gate) Console.Error.WriteLine($"winfsperf [{Clock.Elapsed:mm\\:ss}] {message}");
    }
}

sealed record ToolInfo(string Build, bool Optimized, string? SourceSha256)
{
    public static ToolInfo Inspect()
    {
        var aot = !RuntimeFeature.IsDynamicCodeSupported;
        var optimized = aot || !(Assembly.GetEntryAssembly()?.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled ?? false);
        string? hash = null;
        if (!aot && AppContext.GetData("EntryPointFilePath") is string source && File.Exists(source))
        {
            var text = File.ReadAllText(source).Replace("\r\n", "\n");
            hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        }
        return new(aot ? "release exe" : hash is null ? "build" : "source", optimized, hash);
    }
}

sealed record HostInfo(
    int WindowsBuild,
    string? WindowsVersion,
    string? Edition,
    string? Cpu,
    int LogicalCpus,
    double RamGb,
    bool IsAdmin,
    string ProcessPath,
    bool? RealTimeProtection,
    string? DefenderMode,
    List<string>? ExcludedProcesses,
    List<string>? ExcludedPaths)
{
    public bool ExclusionsVisible => ExcludedProcesses is not null && ExcludedPaths is not null;

    public bool? ProcessExcluded
    {
        get
        {
            if (ExcludedProcesses is null) return null;
            var name = Path.GetFileName(ProcessPath);
            return ExcludedProcesses.Any(e =>
                string.Equals(e, ProcessPath, StringComparison.OrdinalIgnoreCase) ||
                (!e.Contains('\\') && string.Equals(e, name, StringComparison.OrdinalIgnoreCase)));
        }
    }

    public bool? PathExcluded(string path)
    {
        if (ExcludedPaths is null) return null;
        var p = path.TrimEnd('\\') + "\\";
        return ExcludedPaths.Any(e => e.Length > 0 && p.StartsWith(e.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
    }

    public static HostInfo Inspect()
    {
        string? version = null, edition = null, cpu = null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            version = key?.GetValue("DisplayVersion") as string;
            edition = key?.GetValue("EditionID") as string;
            using var processor = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            cpu = (processor?.GetValue("ProcessorNameString") as string)?.Trim();
        }
        catch
        {
        }
        bool admin;
        using (var identity = WindowsIdentity.GetCurrent()) admin = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        var (rt, mode, procs, paths) = Defender();
        return new(
            Environment.OSVersion.Version.Build,
            version,
            edition,
            cpu,
            Environment.ProcessorCount,
            Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (double)(1L << 30), 1),
            admin,
            Environment.ProcessPath ?? "",
            rt,
            mode,
            procs,
            paths);
    }

    private static (bool?, string?, List<string>?, List<string>?) Defender()
    {
        const string script =
            "$s=$null;$p=$null;try{$s=Get-MpComputerStatus -ErrorAction Stop}catch{};try{$p=Get-MpPreference -ErrorAction Stop}catch{};" +
            "[pscustomobject]@{rt=$s.RealTimeProtectionEnabled;mode=$s.AMRunningMode;procs=@($p.ExclusionProcess);paths=@($p.ExclusionPath)}|ConvertTo-Json -Compress";
        var output = Shell.PowerShell(script, TimeSpan.FromSeconds(30));
        if (string.IsNullOrWhiteSpace(output)) return (null, null, null, null);
        try
        {
            var root = JsonNode.Parse(output)!.AsObject();
            bool? rt = root["rt"] is JsonValue r && r.TryGetValue<bool>(out var b) ? b : null;
            var mode = root["mode"] is JsonValue m && m.TryGetValue<string>(out var s) ? s : null;
            return (rt, mode, Strings(root["procs"]), Strings(root["paths"]));
        }
        catch
        {
            return (null, null, null, null);
        }
    }

    private static List<string>? Strings(JsonNode? node)
    {
        if (node is not JsonArray array) return null;
        var values = array.Select(v => v is JsonValue x && x.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null).Select(s => s!).ToList();
        return values.Any(v => v.StartsWith("N/A", StringComparison.OrdinalIgnoreCase)) ? null : values;
    }
}

sealed record Filter(string Name, string Altitude);

sealed class Location
{
    public const string FreshLabelPrefix = "winfsperf-fresh";

    public required char Id { get; init; }
    public required string Path { get; init; }
    public required string Root { get; init; }
    public required string Role { get; init; }
    public required string FileSystem { get; init; }
    public required string Label { get; init; }
    public required string DriveType { get; init; }
    public required bool DevDrive { get; init; }
    public required bool Trusted { get; init; }
    public required bool? ShortNames { get; init; }
    public required double TotalGb { get; init; }
    public required double FreeGb { get; init; }
    public required string? DiskModel { get; init; }
    public required string? DiskBus { get; init; }
    public required List<Filter>? Filters { get; init; }
    public required bool UnderOneDrive { get; init; }
    public required bool? PathExcluded { get; init; }

    public List<Micro> Micro { get; } = [];
    public NameCost? NameCost { get; set; }
    public Checkout? Checkout { get; set; }
    public List<string> Errors { get; } = [];

    public double FreeRatio => TotalGb <= 0 ? 0 : FreeGb / TotalGb;

    public string Describe()
    {
        var parts = new List<string> { Role, FileSystem };
        if (DevDrive) parts.Add(Trusted ? "Dev Drive, trusted" : "Dev Drive");
        parts.Add(ShortNames switch { true => "8.3 names on", false => "8.3 names off", _ => "8.3 unknown" });
        parts.Add($"{FreeGb:0} of {TotalGb:0} GB free");
        if (DiskModel is not null) parts.Add($"{DiskModel}{(DiskBus is null ? "" : $" ({DiskBus})")}");
        return string.Join(", ", parts);
    }

    public static Location Inspect(string path, HostInfo host, char id)
    {
        var root = Win32.VolumePathOf(path) ?? System.IO.Path.GetPathRoot(path) ?? path;
        var info = Win32.VolumeInfoOf(root);
        Win32.GetDiskFreeSpaceEx(root, out var free, out var total, out _);
        var isDriveRoot = root.Length == 3 && root[1] == ':';
        var flags = isDriveRoot ? Win32.PersistentVolumeFlags(root) : null;
        var dev = flags is { } f && (f & Win32.PersistentVolumeStateDevVolume) != 0;
        var trusted = flags is { } g && (g & Win32.PersistentVolumeStateTrustedVolume) != 0;
        var label = info?.Label ?? "";
        var system = string.Equals(root, System.IO.Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase);
        var role = label.StartsWith(FreshLabelPrefix, StringComparison.OrdinalIgnoreCase)
            ? (dev ? "fresh-devdrive" : "fresh-" + (info?.FileSystem ?? "volume").ToLowerInvariant())
            : system ? "system" : dev ? "devdrive" : "other";
        var (model, bus) = isDriveRoot ? Disk(root[0]) : (null, null);
        var volumeName = isDriveRoot ? root.TrimEnd('\\') : Win32.VolumeGuidOf(root) ?? root;
        return new Location
        {
            Id = id,
            Path = path,
            Root = root,
            Role = role,
            FileSystem = info?.FileSystem ?? "unknown",
            Label = label,
            DriveType = Win32.GetDriveType(root) switch { 2 => "removable", 3 => "fixed", 4 => "network", 5 => "optical", 6 => "ramdisk", _ => "unknown" },
            DevDrive = dev,
            Trusted = trusted,
            ShortNames = ProbeShortNames(path),
            TotalGb = Math.Round(total / (double)(1L << 30), 1),
            FreeGb = Math.Round(free / (double)(1L << 30), 1),
            DiskModel = model,
            DiskBus = bus,
            Filters = host.IsAdmin ? Win32.Filters(volumeName) : null,
            UnderOneDrive = OneDriveRoots().Any(r => IsUnder(path, r)),
            PathExcluded = host.PathExcluded(path),
        };
    }

    private static (string?, string?) Disk(char letter)
    {
        var output = Shell.PowerShell(
            $"$d=Get-Partition -DriveLetter {letter} -ErrorAction Stop|Get-Disk -ErrorAction Stop;\"$($d.FriendlyName)|$($d.BusType)\"",
            TimeSpan.FromSeconds(30))?.Trim();
        if (string.IsNullOrEmpty(output) || !output.Contains('|')) return (null, null);
        var parts = output.Split('|');
        return (parts[0].Trim() is { Length: > 0 } m ? m : null, parts[1].Trim() is { Length: > 0 } b ? b : null);
    }

    private static bool? ProbeShortNames(string directory)
    {
        var probe = System.IO.Path.Combine(directory, $"winfsperf-probe-{Environment.ProcessId}");
        var file = System.IO.Path.Combine(probe, "ShortNameGenerationProbe.longextension");
        try
        {
            Directory.CreateDirectory(probe);
            File.WriteAllBytes(file, []);
            var shortPath = Win32.ShortPathOf(file);
            if (shortPath is null) return null;
            return !string.Equals(System.IO.Path.GetFileName(shortPath), System.IO.Path.GetFileName(file), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return null;
        }
        finally
        {
            try { File.Delete(file); } catch { }
            try { Directory.Delete(probe); } catch { }
        }
    }

    private static IEnumerable<string> OneDriveRoots() =>
        new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }
            .Select(Environment.GetEnvironmentVariable)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!);

    private static bool IsUnder(string path, string root) =>
        (path.TrimEnd('\\') + "\\").StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
}

sealed record Phase(string Name, int Ops, double Seconds, double P50Us, double P99Us, long Bytes)
{
    public double MeanUs => Ops == 0 ? 0 : Seconds * 1e6 / Ops;
}

sealed record Micro(int Threads, int Files, int Directories, int Size, List<Phase> Phases);

sealed record NameCost(int Files, double CreateLongUs, double CreateShortUs, double RenameLongUs, double RenameShortUs)
{
    public double CreateExtra => CreateShortUs <= 0 ? 0 : CreateLongUs / CreateShortUs - 1;
    public double RenameExtra => RenameShortUs <= 0 ? 0 : RenameLongUs / RenameShortUs - 1;
}

sealed record CopyResult(double Seconds, int Files, long Bytes, double? ExtraSpaceMb, bool BlockCloneExpected);

sealed record Checkout(string Tree, int Files, int Directories, long Bytes, int Threads, double BulkMBps, List<Phase> Phases, CopyResult? Copy)
{
    public double WriteUsPerFile => Get("write") is { } w && Files > 0 ? w.Seconds * 1e6 / Files : 0;
    public double DataUsPerFile => BulkMBps > 0 && Files > 0 ? Bytes / (BulkMBps * 1e6) * 1e6 / Files : 0;
    public double OverheadShare => WriteUsPerFile <= 0 || DataUsPerFile <= 0 ? 0 : Math.Clamp(1 - DataUsPerFile / WriteUsPerFile, 0, 1);
    public double TotalSeconds => Phases.Sum(p => p.Seconds);
    public Phase? Get(string name) => Phases.FirstOrDefault(p => p.Name == name);
}

sealed record RunResult(ToolInfo Tool, HostInfo Host, List<Location> Locations, string? Label, bool Quick, int Threads, bool Copy);

static class Bench
{
    public static void Measure(Location location, Options options, CancellationToken cancel)
    {
        var needGb = options.Quick ? 1.0 : 4.0;
        if (location.FreeGb < needGb)
        {
            location.Errors.Add($"skipped: needs {needGb:0} GB free, {location.FreeGb:0.#} GB available");
            Log.Write($"{location.Path}: {location.Errors[^1]}");
            return;
        }
        var micro = options.Quick ? new MicroSpec(5_000, 50, 2048) : new MicroSpec(20_000, 200, 2048);
        var tree = options.Quick ? Trees.Quick : Trees.Standard;
        var threads = options.Threads;

        Step(location, "warm-up", cancel, () =>
        {
            MicroRun(location.Path, new MicroSpec(2_000, 20, 2048), 1, true, cancel);
            MicroRun(location.Path, new MicroSpec(2_000, 20, 2048), threads, true, cancel);
        });
        Step(location, $"checkout of a {tree.Files:N0}-file tree", cancel, () => location.Checkout = CheckoutRun(location, tree, threads, options.Copy, cancel));
        Step(location, "small files, 1 thread", cancel, () => location.Micro.Add(MicroRun(location.Path, micro, 1, true, cancel)));
        Step(location, $"small files, {threads} threads", cancel, () => location.Micro.Add(MicroRun(location.Path, micro, threads, true, cancel)));
        if (location.ShortNames == true)
            Step(location, "8.3 name cost", cancel, () => location.NameCost = NameCostRun(location.Path, options.Quick ? 2_000 : 5_000, cancel));
    }

    private static void Step(Location location, string name, CancellationToken cancel, Action action)
    {
        if (cancel.IsCancellationRequested) return;
        Log.Write($"{location.Path}: {name}");
        try
        {
            action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            var message = e is PhaseException p ? $"{name}, {p.Message}" : $"{name}: {e.Message}";
            location.Errors.Add(message);
            Log.Write($"{location.Path}: FAILED {message}");
        }
    }

    public sealed record MicroSpec(int Files, int Directories, int Size);

    public static Micro MicroRun(string location, MicroSpec spec, int threads, bool longNames, CancellationToken cancel)
    {
        using var sandbox = new Sandbox(location);
        var dirs = Enumerable.Range(0, spec.Directories).Select(d => Path.Combine(sandbox.Root, $"d{d:D4}")).ToArray();
        var files = Enumerable.Range(0, spec.Files)
            .Select(i => Path.Combine(dirs[i % dirs.Length], longNames ? Names.LongFile(i, ".cs") : Names.ShortFile(i, ".txt")))
            .ToArray();
        var renamed = files.Select(f => Path.Combine(Path.GetDirectoryName(f)!, "r" + Path.GetFileName(f))).ToArray();
        var payload = Payload.Text(spec.Size);
        var buffers = new ThreadLocal<byte[]>(() => new byte[64 * 1024]);
        var phases = new List<Phase>();
        Timing.Run("mkdir", dirs.Length, threads, cancel, d => { FileOps.MakeDirectory(dirs[d]); return 0; });
        phases.Add(Timing.Run("create", files.Length, threads, cancel, i => { FileOps.CreateAndWrite(files[i], payload); return payload.Length; }));
        phases.Add(Timing.Run("stat", files.Length, threads, cancel, i =>
        {
            var size = FileOps.Stat(files[i]);
            if (size != payload.Length) throw new InvalidDataException($"stat returned {size} bytes, expected {payload.Length}");
            return 0;
        }));
        phases.Add(Timing.Run("read", files.Length, threads, cancel, i =>
        {
            var n = FileOps.ReadAll(files[i], buffers.Value!);
            if (n != payload.Length) throw new InvalidDataException($"read returned {n} bytes, expected {payload.Length}");
            return n;
        }));
        var list = Timing.Run("list", dirs.Length, threads, cancel, d => { FileOps.List(dirs[d]); return 0; });
        var perDir = (double)files.Length / dirs.Length;
        phases.Add(list with { Ops = files.Length, P50Us = list.P50Us / perDir, P99Us = list.P99Us / perDir });
        phases.Add(Timing.Run("rename", files.Length, threads, cancel, i => { FileOps.Rename(files[i], renamed[i]); return 0; }));
        phases.Add(Timing.Run("delete", files.Length, threads, cancel, i => { FileOps.Delete(renamed[i]); return 0; }));
        Timing.Run("rmdir", dirs.Length, threads, cancel, d => { FileOps.RemoveDirectory(dirs[d]); return 0; });
        return new Micro(threads, spec.Files, spec.Directories, spec.Size, phases);
    }

    private static NameCost NameCostRun(string location, int files, CancellationToken cancel)
    {
        var spec = new MicroSpec(files, Math.Max(10, files / 100), 2048);
        double createLong = double.MaxValue, createShort = double.MaxValue, renameLong = double.MaxValue, renameShort = double.MaxValue;
        for (var round = 0; round < 2; round++)
        {
            var s = MicroRun(location, spec, 1, false, cancel);
            var l = MicroRun(location, spec, 1, true, cancel);
            createShort = Math.Min(createShort, s.Phases.First(p => p.Name == "create").MeanUs);
            renameShort = Math.Min(renameShort, s.Phases.First(p => p.Name == "rename").MeanUs);
            createLong = Math.Min(createLong, l.Phases.First(p => p.Name == "create").MeanUs);
            renameLong = Math.Min(renameLong, l.Phases.First(p => p.Name == "rename").MeanUs);
        }
        return new NameCost(files, createLong, createShort, renameLong, renameShort);
    }

    private static Checkout CheckoutRun(Location location, TreeSpec spec, int threads, bool copy, CancellationToken cancel)
    {
        var tree = Trees.Generate(spec);
        using var sandbox = new Sandbox(location.Path);
        var root = Path.Combine(sandbox.Root, "tree");
        Directory.CreateDirectory(root);
        var levels = Levels(tree.Directories, root);
        var allDirs = new[] { root }.Concat(levels.SelectMany(l => l)).ToArray();
        var paths = tree.Files.Select(f => Path.Combine(root, f.Path)).ToArray();
        var content = Payload.Text(Math.Max(1, tree.Files.Max(f => f.Size)));
        var buffers = new ThreadLocal<byte[]>(() => new byte[1 << 20]);
        var phases = new List<Phase>
        {
            Timing.RunLevels("mkdir", levels, threads, cancel, FileOps.MakeDirectory),
            Timing.Run("write", paths.Length, threads, cancel, i => { FileOps.CreateAndWrite(paths[i], content.AsSpan(0, tree.Files[i].Size)); return tree.Files[i].Size; }),
            Timing.Run("stat", paths.Length, threads, cancel, i =>
            {
                var size = FileOps.Stat(paths[i]);
                if (size != tree.Files[i].Size) throw new InvalidDataException($"stat returned {size} bytes for {tree.Files[i].Path}, expected {tree.Files[i].Size}");
                return 0;
            }),
            Timing.Run("walk", allDirs.Length, threads, cancel, d => { FileOps.List(allDirs[d]); return 0; }),
            Timing.Run("read", paths.Length, threads, cancel, i =>
            {
                var n = FileOps.ReadAll(paths[i], buffers.Value!);
                if (n != tree.Files[i].Size) throw new InvalidDataException($"read returned {n} bytes for {tree.Files[i].Path}, expected {tree.Files[i].Size}");
                return n;
            }),
        };
        CopyResult? copied = null;
        if (copy)
        {
            Log.Write($"{location.Path}: copy of the tree");
            var target = Path.Combine(sandbox.Root, "copy");
            Directory.CreateDirectory(target);
            var copyLevels = Levels(tree.Directories, target);
            var targets = tree.Files.Select(f => Path.Combine(target, f.Path)).ToArray();
            var (before, steadyBefore) = SettledFreeBytes(location.Root, cancel);
            var clock = Stopwatch.StartNew();
            Timing.RunLevels("copy-mkdir", copyLevels, threads, cancel, FileOps.MakeDirectory);
            Timing.Run("copy", paths.Length, threads, cancel, i => { FileOps.Copy(paths[i], targets[i]); return tree.Files[i].Size; });
            clock.Stop();
            var (after, steadyAfter) = SettledFreeBytes(location.Root, cancel);
            double? extra = steadyBefore && steadyAfter && after <= before ? Math.Round((before - after) / 1e6, 1) : null;
            copied = new CopyResult(clock.Elapsed.TotalSeconds, paths.Length, tree.Bytes, extra,
                location.FileSystem.Equals("ReFS", StringComparison.OrdinalIgnoreCase) && Environment.OSVersion.Version.Build >= 26100);
            Timing.Run("copy-delete", targets.Length, threads, cancel, i => { FileOps.Delete(targets[i]); return 0; });
            Timing.RunLevels("copy-rmdir", copyLevels.AsEnumerable().Reverse().ToList(), threads, cancel, FileOps.RemoveDirectory);
        }
        phases.Add(Timing.Run("delete", paths.Length, threads, cancel, i => { FileOps.Delete(paths[i]); return 0; }));
        phases.Add(Timing.RunLevels("rmdir", levels.AsEnumerable().Reverse().ToList(), threads, cancel, FileOps.RemoveDirectory));
        var bulk = Bulk(sandbox.Root, tree.Bytes, cancel);
        return new Checkout(spec.Name, tree.Files.Count, tree.Directories.Count, tree.Bytes, threads, bulk, phases, copied);
    }

    private static List<IReadOnlyList<string>> Levels(List<string> directories, string root) =>
        directories
            .GroupBy(d => d.Count(c => c == '\\'))
            .OrderBy(g => g.Key)
            .Select(g => (IReadOnlyList<string>)g.Select(d => Path.Combine(root, d)).ToList())
            .ToList();

    private static long FreeBytes(string root)
    {
        Win32.GetDiskFreeSpaceEx(root, out var free, out _, out _);
        return (long)free;
    }

    private static (long Free, bool Steady) SettledFreeBytes(string root, CancellationToken cancel)
    {
        var last = FreeBytes(root);
        var stable = 0;
        for (var i = 0; i < 30 && stable < 3; i++)
        {
            cancel.WaitHandle.WaitOne(1000);
            cancel.ThrowIfCancellationRequested();
            var now = FreeBytes(root);
            stable = Math.Abs(now - last) < (1 << 20) ? stable + 1 : 0;
            last = now;
        }
        return (last, stable >= 3);
    }

    private static double Bulk(string root, long bytes, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var size = (int)Math.Clamp(bytes, 1 << 20, 256L << 20);
        var data = Payload.Text(size);
        var path = Path.Combine(root, "bulk.bin");
        FileOps.CreateAndWrite(path, data.AsSpan(0, 1 << 20));
        FileOps.Delete(path);
        var best = double.MaxValue;
        for (var round = 0; round < 2; round++)
        {
            var clock = Stopwatch.StartNew();
            FileOps.CreateAndWrite(path, data);
            best = Math.Min(best, clock.Elapsed.TotalSeconds);
            FileOps.Delete(path);
        }
        return size / 1e6 / Math.Max(best, 1e-9);
    }
}

sealed class PhaseException(string phase, Exception inner) : Exception($"{phase}: {inner.Message}", inner);

static class Timing
{
    public static Phase Run(string name, int count, int threads, CancellationToken cancel, Func<int, long> op)
    {
        var (samples, seconds, bytes) = Raw(name, count, threads, cancel, op);
        return Summarize(name, samples, seconds, bytes);
    }

    public static Phase RunLevels(string name, IReadOnlyList<IReadOnlyList<string>> levels, int threads, CancellationToken cancel, Action<string> op)
    {
        var samples = new List<long>();
        var seconds = 0.0;
        foreach (var level in levels)
        {
            var (s, t, _) = Raw(name, level.Count, threads, cancel, i => { op(level[i]); return 0; });
            samples.AddRange(s);
            seconds += t;
        }
        return Summarize(name, samples.ToArray(), seconds, 0);
    }

    private static (long[], double, long) Raw(string name, int count, int threads, CancellationToken cancel, Func<int, long> op)
    {
        var samples = new long[count];
        var bytes = new long[threads];
        var next = -1;
        Exception? failure = null;
        const int chunk = 16;
        var wall = Stopwatch.StartNew();
        var workers = Enumerable.Range(0, threads).Select(t => new Thread(() =>
        {
            try
            {
                while (!cancel.IsCancellationRequested && Volatile.Read(ref failure) is null)
                {
                    var start = Interlocked.Add(ref next, chunk) - chunk + 1;
                    if (start >= count) return;
                    var end = Math.Min(count, start + chunk);
                    for (var i = start; i < end; i++)
                    {
                        var t0 = Stopwatch.GetTimestamp();
                        bytes[t] += op(i);
                        samples[i] = Stopwatch.GetTimestamp() - t0;
                    }
                }
            }
            catch (Exception e)
            {
                Interlocked.CompareExchange(ref failure, e, null);
            }
        }, 1 << 20) { IsBackground = true, Name = $"winfsperf-{name}-{t}" }).ToList();
        workers.ForEach(w => w.Start());
        workers.ForEach(w => w.Join());
        wall.Stop();
        if (failure is not null) throw new PhaseException(name, failure);
        cancel.ThrowIfCancellationRequested();
        return (samples, wall.Elapsed.TotalSeconds, bytes.Sum());
    }

    private static Phase Summarize(string name, long[] ticks, double seconds, long bytes)
    {
        var us = ticks.Select(t => t * 1e6 / Stopwatch.Frequency).ToArray();
        Array.Sort(us);
        double Pct(double p) => us.Length == 0 ? 0 : us[Math.Min(us.Length - 1, (int)(p * us.Length))];
        return new Phase(name, us.Length, seconds, Pct(0.50), Pct(0.99), bytes);
    }
}

sealed class Sandbox : IDisposable
{
    public string Root { get; }

    public Sandbox(string location)
    {
        Root = Path.Combine(location, $"winfsperf-{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..6]}");
        Directory.CreateDirectory(Root);
    }

    public void Dispose()
    {
        for (var attempt = 0; attempt < 3 && Directory.Exists(Root); attempt++)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(Root, true);
            }
            catch
            {
                Thread.Sleep(500);
            }
        }
        if (Directory.Exists(Root)) Log.Write($"could not fully remove {Root}; delete it by hand");
    }
}

sealed record TreeSpec(string Name, int Files, int Directories, double Mu, double Sigma, int CapBytes, int MaxDepth, string[] Extensions);

sealed record TreeFile(string Path, int Size);

sealed record WorkTree(List<string> Directories, List<TreeFile> Files)
{
    public long Bytes => Files.Sum(f => (long)f.Size);
}

static class Trees
{
    public static readonly TreeSpec Standard = new("source-95k", 95_000, 6_200, 8.6, 1.3, 2_000_000, 7,
        [".c", ".c", ".c", ".c", ".h", ".h", ".h", ".cs", ".ts", ".json", ".md", ".txt"]);

    public static readonly TreeSpec Quick = new("source-20k", 20_000, 1_300, 8.6, 1.3, 1_000_000, 6,
        [".c", ".c", ".c", ".c", ".h", ".h", ".h", ".cs", ".ts", ".json", ".md", ".txt"]);

    public static WorkTree Generate(TreeSpec spec, int seed = 20261209)
    {
        var random = new Random(seed);
        var dirs = new List<(string Path, int Depth)> { ("", 0) };
        for (var i = 1; i < spec.Directories; i++)
        {
            var a = dirs[random.Next(dirs.Count)];
            var b = dirs[random.Next(dirs.Count)];
            var parent = a.Depth <= b.Depth ? a : b;
            if (parent.Depth >= spec.MaxDepth) parent = dirs[random.Next(Math.Min(dirs.Count, 32))];
            var name = Names.Directory(random, i);
            dirs.Add((parent.Path.Length == 0 ? name : parent.Path + "\\" + name, parent.Depth + 1));
        }
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<TreeFile>(spec.Files);
        for (var i = 0; i < spec.Files; i++)
        {
            var dir = dirs[(int)(Math.Pow(random.NextDouble(), 1.4) * dirs.Count)].Path;
            var extension = spec.Extensions[random.Next(spec.Extensions.Length)];
            var name = Names.File(random, i, extension);
            var path = dir.Length == 0 ? name : dir + "\\" + name;
            if (!taken.Add(path))
            {
                path = (dir.Length == 0 ? "" : dir + "\\") + Path.GetFileNameWithoutExtension(name) + i + extension;
                taken.Add(path);
            }
            var size = (int)Math.Clamp(Math.Exp(spec.Mu + spec.Sigma * Gaussian(random)), 0, spec.CapBytes);
            files.Add(new TreeFile(path, size));
        }
        files.Sort((x, y) => string.CompareOrdinal(x.Path, y.Path));
        return new WorkTree(dirs.Skip(1).Select(d => d.Path).ToList(), files);
    }

    private static double Gaussian(Random random)
    {
        var u1 = 1.0 - random.NextDouble();
        var u2 = random.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }
}

static class Names
{
    private static readonly string[] Prefixes =
    [
        "Account", "Async", "Buffer", "Cache", "Channel", "Client", "Compiler", "Config", "Content", "Core",
        "Data", "Debug", "Device", "Driver", "Event", "Feature", "Format", "Graph", "Handler", "Index",
        "Input", "Layout", "Memory", "Message", "Metric", "Model", "Network", "Package", "Parser", "Pipeline",
        "Policy", "Render", "Request", "Resource", "Runtime", "Schema", "Session", "Shader", "Storage", "Stream",
        "Symbol", "Task", "Texture", "Thread", "Token", "Transport", "User", "Value", "Vector", "Window",
    ];

    private static readonly string[] Suffixes =
    [
        "Service", "Manager", "Provider", "Factory", "Builder", "Controller", "Resolver", "Validator", "Reader", "Writer",
        "Helpers", "Extensions", "Options", "Tests", "Utils", "Types", "Store", "View", "Context", "Adapter",
    ];

    private static readonly string[] DirectoryWords =
    [
        "src", "lib", "core", "include", "tests", "drivers", "net", "fs", "tools", "docs", "common", "internal",
        "platform", "runtime", "modules", "components", "services", "utils", "api", "build", "scripts", "assets",
        "arch", "kernel", "crypto", "sound", "media", "gpu", "ui", "server", "client", "shared", "plugins", "vendor",
    ];

    public static string LongFile(int i, string extension) =>
        $"{Prefixes[i % Prefixes.Length]}{Suffixes[i / Prefixes.Length % Suffixes.Length]}{i:D5}{extension}";

    public static string ShortFile(int i, string extension) => $"f{i:D6}{extension}";

    public static string Directory(Random random, int i) =>
        i % 3 == 0
            ? $"{DirectoryWords[random.Next(DirectoryWords.Length)]}{i}"
            : $"{DirectoryWords[random.Next(DirectoryWords.Length)]}-{Prefixes[random.Next(Prefixes.Length)].ToLowerInvariant()}{i}";

    public static string File(Random random, int i, string extension)
    {
        var p = Prefixes[random.Next(Prefixes.Length)];
        var s = Suffixes[random.Next(Suffixes.Length)];
        return random.Next(4) switch
        {
            0 => $"{p}{s}{extension}",
            1 => $"{p.ToLowerInvariant()}_{s.ToLowerInvariant()}{extension}",
            2 => $"{p.ToLowerInvariant()}-{s.ToLowerInvariant()}-{i}{extension}",
            _ => $"{p}{s}{i}{extension}",
        };
    }
}

static class Payload
{
    private static readonly byte[] Alphabet = "abcdefghijklmnopqrstuvwxyz0123456789 ;{}()=\n"u8.ToArray();

    public static byte[] Text(int size)
    {
        var data = new byte[size];
        for (var i = 0; i < size; i++) data[i] = Alphabet[(i * 7 + i / 13) % Alphabet.Length];
        return data;
    }
}

static unsafe class FileOps
{
    public static void CreateAndWrite(string path, ReadOnlySpan<byte> data)
    {
        using var handle = Win32.CreateFile(path, Win32.GenericWrite, 1, 0, Win32.CreateAlways, Win32.FileAttributeNormal, 0);
        if (handle.IsInvalid) throw Win32.LastError("create", path);
        fixed (byte* p = data)
        {
            var offset = 0;
            while (offset < data.Length)
            {
                if (!Win32.WriteFile(handle, p + offset, (uint)Math.Min(data.Length - offset, 1 << 20), out var written, 0))
                    throw Win32.LastError("write", path);
                offset += (int)written;
            }
        }
    }

    public static long Stat(string path)
    {
        if (!Win32.GetFileAttributesEx(path, 0, out var data)) throw Win32.LastError("stat", path);
        return ((long)data.FileSizeHigh << 32) | data.FileSizeLow;
    }

    public static long ReadAll(string path, Span<byte> buffer)
    {
        using var handle = Win32.CreateFile(path, Win32.GenericRead, 1, 0, Win32.OpenExisting, Win32.FileFlagSequentialScan, 0);
        if (handle.IsInvalid) throw Win32.LastError("open", path);
        long total = 0;
        fixed (byte* p = buffer)
        {
            while (true)
            {
                if (!Win32.ReadFile(handle, p, (uint)buffer.Length, out var read, 0)) throw Win32.LastError("read", path);
                if (read == 0) return total;
                total += read;
            }
        }
    }

    public static int List(string directory)
    {
        var handle = Win32.FindFirstFileEx(Path.Combine(directory, "*"), Win32.FindExInfoBasic, out _, Win32.FindExSearchNameMatch, 0, Win32.FindFirstExLargeFetch);
        if (handle == -1) throw Win32.LastError("list", directory);
        var count = 1;
        try
        {
            while (Win32.FindNextFile(handle, out _)) count++;
        }
        finally
        {
            Win32.FindClose(handle);
        }
        return count;
    }

    public static void Copy(string from, string to)
    {
        if (!Win32.CopyFile(from, to, true)) throw Win32.LastError("copy", from);
    }

    public static void Rename(string from, string to)
    {
        if (!Win32.MoveFileEx(from, to, 0)) throw Win32.LastError("rename", from);
    }

    public static void Delete(string path)
    {
        if (!Win32.DeleteFile(path)) throw Win32.LastError("delete", path);
    }

    public static void MakeDirectory(string path)
    {
        if (!Win32.CreateDirectory(path, 0)) throw Win32.LastError("mkdir", path);
    }

    public static void RemoveDirectory(string path)
    {
        if (!Win32.RemoveDirectory(path)) throw Win32.LastError("rmdir", path);
    }
}

static class Shell
{
    public static string? PowerShell(string script, TimeSpan timeout)
    {
        try
        {
            var info = new ProcessStartInfo("powershell.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command", script }) info.ArgumentList.Add(a);
            using var process = Process.Start(info);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeout))
            {
                try { process.Kill(true); } catch { }
                return null;
            }
            return process.ExitCode == 0 ? output.Result : null;
        }
        catch
        {
            return null;
        }
    }
}

static unsafe partial class Win32
{
    public const uint GenericRead = 0x80000000;
    public const uint GenericWrite = 0x40000000;
    public const uint CreateAlways = 2;
    public const uint OpenExisting = 3;
    public const uint FileAttributeNormal = 0x80;
    public const uint FileFlagBackupSemantics = 0x02000000;
    public const uint FileFlagSequentialScan = 0x08000000;
    public const int FindExInfoBasic = 1;
    public const int FindExSearchNameMatch = 0;
    public const int FindFirstExLargeFetch = 2;
    public const uint FsctlQueryPersistentVolumeState = 0x0009023C;
    public const uint PersistentVolumeStateDevVolume = 0x00002000;
    public const uint PersistentVolumeStateTrustedVolume = 0x00004000;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct FileAttributeData
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint FileSizeHigh;
        public uint FileSizeLow;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
    public struct FindData
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint Reserved0;
        public uint Reserved1;
        public fixed char FileName[260];
        public fixed char AlternateFileName[14];
        public uint FileType;
        public uint CreatorType;
        public ushort FinderFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PersistentVolumeInformation
    {
        public uint VolumeFlags;
        public uint FlagMask;
        public uint Version;
        public uint Reserved;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WriteFile(SafeFileHandle handle, byte* buffer, uint count, out uint written, nint overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ReadFile(SafeFileHandle handle, byte* buffer, uint count, out uint read, nint overlapped);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileAttributesExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetFileAttributesEx(string name, int level, out FileAttributeData data);

    [LibraryImport("kernel32.dll", EntryPoint = "CopyFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CopyFile(string from, string to, [MarshalAs(UnmanagedType.Bool)] bool failIfExists);

    [LibraryImport("kernel32.dll", EntryPoint = "DeleteFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteFile(string name);

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool MoveFileEx(string from, string to, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateDirectoryW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CreateDirectory(string name, nint security);

    [LibraryImport("kernel32.dll", EntryPoint = "RemoveDirectoryW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool RemoveDirectory(string name);

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint FindFirstFileEx(string name, int infoLevel, out FindData data, int searchOp, nint filter, int flags);

    [LibraryImport("kernel32.dll", EntryPoint = "FindNextFileW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FindNextFile(nint handle, out FindData data);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FindClose(nint handle);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetVolumePathName(string path, char* buffer, uint length);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetVolumeNameForVolumeMountPoint(string mountPoint, char* buffer, uint length);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetVolumeInformation(string root, char* label, uint labelLength, out uint serial, out uint maxComponent, out uint flags, char* fsName, uint fsNameLength);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetDiskFreeSpaceEx(string root, out ulong freeToCaller, out ulong total, out ulong totalFree);

    [LibraryImport("kernel32.dll", EntryPoint = "GetShortPathNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint GetShortPathName(string longPath, char* buffer, uint length);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDriveTypeW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint GetDriveType(string root);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeviceIoControl(SafeFileHandle device, uint code, void* input, uint inputSize, void* output, uint outputSize, out uint returned, nint overlapped);

    [LibraryImport("fltlib.dll", EntryPoint = "FilterVolumeInstanceFindFirst", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int FilterVolumeInstanceFindFirst(string volumeName, int infoClass, byte* buffer, uint bufferSize, out uint returned, out nint findHandle);

    [LibraryImport("fltlib.dll", EntryPoint = "FilterVolumeInstanceFindNext")]
    public static partial int FilterVolumeInstanceFindNext(nint findHandle, int infoClass, byte* buffer, uint bufferSize, out uint returned);

    [LibraryImport("fltlib.dll", EntryPoint = "FilterVolumeInstanceFindClose")]
    public static partial int FilterVolumeInstanceFindClose(nint findHandle);

    public static Win32Exception LastError(string what, string path) => new(Marshal.GetLastPInvokeError(), $"{what} failed for {path}");

    public static string? VolumePathOf(string path)
    {
        var buffer = stackalloc char[1024];
        return GetVolumePathName(path, buffer, 1024) ? new string(buffer) : null;
    }

    public static string? VolumeGuidOf(string mountPoint)
    {
        var buffer = stackalloc char[128];
        return GetVolumeNameForVolumeMountPoint(mountPoint, buffer, 128) ? new string(buffer) : null;
    }

    public static (string FileSystem, string Label)? VolumeInfoOf(string root)
    {
        var label = stackalloc char[261];
        var fs = stackalloc char[261];
        return GetVolumeInformation(root, label, 261, out _, out _, out _, fs, 261) ? (new string(fs), new string(label)) : null;
    }

    public static string? ShortPathOf(string path)
    {
        var buffer = stackalloc char[1024];
        var n = GetShortPathName(path, buffer, 1024);
        return n == 0 || n >= 1024 ? null : new string(buffer, 0, (int)n);
    }

    public static uint? PersistentVolumeFlags(string driveRoot)
    {
        using var handle = CreateFile(driveRoot, 0, 7, 0, OpenExisting, FileFlagBackupSemantics, 0);
        if (handle.IsInvalid) return null;
        var input = new PersistentVolumeInformation { Version = 1, FlagMask = uint.MaxValue };
        var output = new PersistentVolumeInformation();
        return DeviceIoControl(handle, FsctlQueryPersistentVolumeState, &input, (uint)sizeof(PersistentVolumeInformation), &output, (uint)sizeof(PersistentVolumeInformation), out _, 0)
            ? output.VolumeFlags
            : null;
    }

    public static List<Filter>? Filters(string volumeName)
    {
        const uint size = 64 * 1024;
        var buffer = (byte*)NativeMemory.Alloc(size);
        nint find = 0;
        try
        {
            var result = new List<Filter>();
            var hr = FilterVolumeInstanceFindFirst(volumeName, 2, buffer, size, out _, out find);
            while (hr == 0)
            {
                string Read(int lengthOffset, int bufferOffset)
                {
                    var length = *(ushort*)(buffer + lengthOffset);
                    var offset = *(ushort*)(buffer + bufferOffset);
                    return new string((char*)(buffer + offset), 0, length / 2);
                }
                result.Add(new Filter(Read(16, 18), Read(4, 6)));
                hr = FilterVolumeInstanceFindNext(find, 2, buffer, size, out _);
            }
            return (hr & 0xFFFF) == 259
                ? result.OrderByDescending(f => double.TryParse(f.Altitude, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0).ToList()
                : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (find != 0) FilterVolumeInstanceFindClose(find);
            NativeMemory.Free(buffer);
        }
    }
}

static class Json
{
    public static JsonObject Build(RunResult run, string command)
    {
        var host = run.Host;
        return new JsonObject
        {
            ["schema"] = App.Schema,
            ["tool"] = new JsonObject
            {
                ["version"] = App.Version,
                ["build"] = run.Tool.Build,
                ["optimized"] = run.Tool.Optimized,
                ["source_sha256"] = run.Tool.SourceSha256,
                ["runtime"] = Environment.Version.ToString(),
            },
            ["command"] = command,
            ["label"] = run.Label,
            ["quick"] = run.Quick,
            ["threads"] = run.Threads,
            ["host"] = new JsonObject
            {
                ["windows_build"] = host.WindowsBuild,
                ["windows_version"] = host.WindowsVersion,
                ["edition"] = host.Edition,
                ["cpu"] = host.Cpu,
                ["logical_cpus"] = host.LogicalCpus,
                ["ram_gb"] = host.RamGb,
                ["elevated"] = host.IsAdmin,
                ["defender"] = new JsonObject
                {
                    ["realtime"] = host.RealTimeProtection,
                    ["mode"] = host.DefenderMode,
                    ["exclusions_visible"] = host.ExclusionsVisible,
                    ["this_process_excluded"] = host.ProcessExcluded,
                },
            },
            ["locations"] = new JsonArray(run.Locations.Select(Location).ToArray<JsonNode?>()),
        };
    }

    private static JsonObject Location(Location l) => new()
    {
        ["id"] = l.Id.ToString(),
        ["role"] = l.Role,
        ["filesystem"] = l.FileSystem,
        ["dev_drive"] = l.DevDrive,
        ["trusted"] = l.Trusted,
        ["short_names"] = l.ShortNames,
        ["drive_type"] = l.DriveType,
        ["size_gb"] = l.TotalGb,
        ["free_ratio"] = Math.Round(l.FreeRatio, 3),
        ["disk_model"] = l.DiskModel,
        ["disk_bus"] = l.DiskBus,
        ["filters"] = l.Filters is null ? null : new JsonArray(l.Filters.Select(f => (JsonNode?)new JsonObject { ["name"] = f.Name, ["altitude"] = f.Altitude }).ToArray()),
        ["under_onedrive"] = l.UnderOneDrive,
        ["defender_path_excluded"] = l.PathExcluded,
        ["small_files"] = new JsonArray(l.Micro.Select(m => (JsonNode?)new JsonObject
        {
            ["threads"] = m.Threads,
            ["files"] = m.Files,
            ["directories"] = m.Directories,
            ["file_size"] = m.Size,
            ["us_per_file"] = Phases(m.Phases, p => R(p.MeanUs)),
            ["p50_us"] = Phases(m.Phases, p => R(p.P50Us)),
            ["p99_us"] = Phases(m.Phases, p => R(p.P99Us)),
        }).ToArray()),
        ["short_name_cost"] = l.NameCost is not { } n ? null : new JsonObject
        {
            ["files"] = n.Files,
            ["create_long_us"] = R(n.CreateLongUs),
            ["create_short_us"] = R(n.CreateShortUs),
            ["rename_long_us"] = R(n.RenameLongUs),
            ["rename_short_us"] = R(n.RenameShortUs),
            ["create_extra"] = Math.Round(n.CreateExtra, 3),
            ["rename_extra"] = Math.Round(n.RenameExtra, 3),
        },
        ["checkout"] = l.Checkout is not { } c ? null : new JsonObject
        {
            ["tree"] = c.Tree,
            ["files"] = c.Files,
            ["directories"] = c.Directories,
            ["bytes"] = c.Bytes,
            ["threads"] = c.Threads,
            ["seconds"] = Phases(c.Phases, p => Math.Round(p.Seconds, 3)),
            ["total_seconds"] = Math.Round(c.TotalSeconds, 3),
            ["large_file_mb_per_s"] = Math.Round(c.BulkMBps, 1),
            ["write_us_per_file"] = R(c.WriteUsPerFile),
            ["data_us_per_file"] = R(c.DataUsPerFile),
            ["overhead_share"] = Math.Round(c.OverheadShare, 3),
            ["copy"] = c.Copy is not { } k ? null : new JsonObject
            {
                ["seconds"] = Math.Round(k.Seconds, 3),
                ["files"] = k.Files,
                ["bytes"] = k.Bytes,
                ["extra_space_mb"] = k.ExtraSpaceMb,
                ["block_clone_expected"] = k.BlockCloneExpected,
            },
        },
        ["errors"] = new JsonArray(l.Errors.Select(e => (JsonNode?)JsonValue.Create(Scrub(e, l))).ToArray()),
    };

    private static JsonObject Phases(List<Phase> phases, Func<Phase, double> value)
    {
        var o = new JsonObject();
        foreach (var p in phases) o[p.Name] = value(p);
        return o;
    }

    private static double R(double v) => Math.Round(v, 2);

    private static string Scrub(string text, Location l)
    {
        var scrubbed = text.Replace(l.Path, $"<{l.Id}>", StringComparison.OrdinalIgnoreCase);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 0) scrubbed = scrubbed.Replace(profile, "<profile>", StringComparison.OrdinalIgnoreCase);
        return scrubbed.Replace(Environment.UserName, "<user>", StringComparison.OrdinalIgnoreCase)
            .Replace(Environment.MachineName, "<machine>", StringComparison.OrdinalIgnoreCase);
    }
}

static class Report
{
    private static readonly string[] MicroOrder = ["create", "stat", "read", "list", "rename", "delete"];

    public static string Text(RunResult run, string command)
    {
        var s = new StringBuilder();
        var h = run.Host;
        s.AppendLine($"WINFSPERF {App.Version}  ({run.Tool.Build}, {(run.Tool.Optimized ? "optimized" : "not optimized")}{(run.Label is null ? "" : $", label: {run.Label}")}{(run.Quick ? ", quick" : "")})");
        s.AppendLine();
        s.AppendLine("HOST");
        s.AppendLine($"  Windows {h.WindowsVersion} build {h.WindowsBuild} {h.Edition}".TrimEnd());
        s.AppendLine($"  {h.Cpu ?? "unknown CPU"}, {h.LogicalCpus} logical CPUs, {h.RamGb:0} GB RAM");
        s.AppendLine($"  elevated: {(h.IsAdmin ? "yes" : "no (filter drivers and Defender exclusions are not visible)")}");
        s.AppendLine($"  Defender real-time protection: {Tri(h.RealTimeProtection)}{(h.DefenderMode is null ? "" : $" ({h.DefenderMode})")}");
        s.AppendLine($"  this process: {h.ProcessPath}");
        s.AppendLine($"  this process excluded from Defender: {Tri(h.ProcessExcluded, "unknown (needs elevation)")}");
        s.AppendLine();
        s.AppendLine("LOCATIONS");
        foreach (var l in run.Locations)
        {
            s.AppendLine($"  {l.Id}  {l.Path}");
            s.AppendLine($"     {l.Describe()}");
            if (l.Filters is not null) s.AppendLine($"     filters: {(l.Filters.Count == 0 ? "none" : string.Join(", ", l.Filters.Select(f => $"{f.Name} ({f.Altitude})")))}");
            if (l.UnderOneDrive) s.AppendLine("     inside a OneDrive folder");
            if (l.PathExcluded is { } e) s.AppendLine($"     folder excluded from Defender: {(e ? "yes" : "no")}");
        }
        if (command != "run") return s.ToString();

        foreach (var l in run.Locations)
        {
            s.AppendLine();
            s.AppendLine($"RESULTS {l.Id}  {l.Path}");
            if (l.Micro.Count > 0)
            {
                var m = l.Micro[0];
                s.AppendLine($"  small files: {m.Files:N0} x {m.Size / 1024.0:0.#} KB in {m.Directories} folders, microseconds per file (wall time / files)");
                var rows = new List<string[]> { new[] { "" }.Concat(MicroOrder).ToArray() };
                foreach (var r in l.Micro)
                    rows.Add(new[] { $"{r.Threads} thread{(r.Threads == 1 ? "" : "s")}" }.Concat(MicroOrder.Select(p => r.Phases.FirstOrDefault(x => x.Name == p) is { } x ? $"{x.MeanUs:0.0}" : "-")).ToArray());
                Table(s, rows);
            }
            if (l.NameCost is { } n)
                s.AppendLine($"  8.3 short names: create {n.CreateLongUs:0.0} vs {n.CreateShortUs:0.0} us ({Pct(n.CreateExtra)}), rename {n.RenameLongUs:0.0} vs {n.RenameShortUs:0.0} us ({Pct(n.RenameExtra)}), long vs 8.3-compatible names");
            else if (l.ShortNames == false)
                s.AppendLine("  8.3 short names: off on this volume");
            if (l.Checkout is { } c)
            {
                s.AppendLine($"  checkout: {c.Files:N0} files, {c.Directories:N0} folders, {c.Bytes / 1e6:N0} MB, {c.Threads} threads, seconds");
                var names = c.Phases.Select(p => p.Name).ToArray();
                Table(s, [["", .. names, "total"], ["seconds", .. c.Phases.Select(p => $"{p.Seconds:0.00}"), $"{c.TotalSeconds:0.00}"]]);
                s.AppendLine($"  write cost per file: {c.WriteUsPerFile:0.0} us; moving the bytes alone: {c.DataUsPerFile:0.0} us (same data as one large file at {c.BulkMBps:N0} MB/s); per-file overhead: {c.OverheadShare * 100:0}%");
                if (c.Copy is { } k)
                    s.AppendLine($"  copy of the tree (CopyFile): {k.Seconds:0.00} s, {k.Seconds * 1e6 / k.Files:0} us per file, {(k.ExtraSpaceMb is { } mb ? $"{mb:N0} MB extra space" : "extra space not measurable (the volume was still freeing space from earlier deletes)")} for {k.Bytes / 1e6:N0} MB of files{(k.BlockCloneExpected ? ", block cloning expected" : "")}");
            }
            foreach (var e in l.Errors) s.AppendLine($"  ERROR {e}");
        }

        var measured = run.Locations.Where(l => l.Micro.Count > 0 || l.Checkout is not null).ToList();
        if (measured.Count > 1)
        {
            s.AppendLine();
            s.AppendLine("COMPARISON");
            var rows = new List<string[]> { new[] { "", "create 1t", "rename 1t", "delete 1t", $"create {run.Threads}t", "checkout s", "write us/file", "overhead", "copy s", "copy MB" } };
            foreach (var l in measured)
            {
                var one = l.Micro.FirstOrDefault(m => m.Threads == 1);
                var many = l.Micro.FirstOrDefault(m => m.Threads != 1);
                string P(Micro? m, string p) => m?.Phases.FirstOrDefault(x => x.Name == p) is { } x ? $"{x.MeanUs:0.0}" : "-";
                rows.Add([
                    $"{l.Id} {l.Role} {l.FileSystem}",
                    P(one, "create"), P(one, "rename"), P(one, "delete"), P(many, "create"),
                    l.Checkout is { } c ? $"{c.TotalSeconds:0.0}" : "-",
                    l.Checkout is { } d ? $"{d.WriteUsPerFile:0}" : "-",
                    l.Checkout is { } e ? $"{e.OverheadShare * 100:0}%" : "-",
                    l.Checkout?.Copy is { } k ? $"{k.Seconds:0.0}" : "-",
                    l.Checkout?.Copy is { ExtraSpaceMb: { } mb } ? $"{mb:N0}" : "-",
                ]);
            }
            Table(s, rows);
        }
        return s.ToString();
    }

    private static string Tri(bool? value, string unknown = "unknown") => value switch { true => "yes", false => "no", _ => unknown };

    private static string Pct(double extra) => $"{(extra >= 0 ? "+" : "")}{extra * 100:0}%";

    private static void Table(StringBuilder s, List<string[]> rows)
    {
        var columns = rows.Max(r => r.Length);
        var widths = Enumerable.Range(0, columns).Select(c => rows.Max(r => c < r.Length ? r[c].Length : 0)).ToArray();
        foreach (var row in rows)
        {
            s.Append("    ");
            for (var c = 0; c < row.Length; c++)
                s.Append(c == 0 ? row[c].PadRight(widths[c]) : "  " + row[c].PadLeft(widths[c]));
            s.AppendLine();
        }
    }
}
