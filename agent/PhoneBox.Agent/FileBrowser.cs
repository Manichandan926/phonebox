using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace PhoneBox.Agent;

/// <summary>One row of a folder listing as the phone sees it: an id the agent handed out, never a path.</summary>
public sealed record FileEntryView(string Id, string Name, bool Dir, long Size, long Modified);

/// <summary>A page of a folder (or of the starting list when <see cref="Root"/>): <see cref="Total"/> rows in all.</summary>
public sealed record FileListing(string? Id, bool Root, int Total, bool Truncated, int Offset, IReadOnlyList<FileEntryView> Entries);

/// <summary>What the phone may show of a file: its text (the first part), a picture, or only that it has no preview.</summary>
public sealed record FilePreviewView(string Kind, string Name, long Size, string? Text, string? Mime, string? Data, bool Truncated);

/// <summary>A refused request: a code the phone translates and an English text.</summary>
public sealed record FileError(string Code, string Error);

/// <summary>
/// The File dial widget: browse the files and folders of this computer from the phone, read a file, open it, run it.
/// <para>
/// Every part is opt-in, per widget, and off by default (<c>browse</c>, <c>allowPreview</c>, <c>allowOpen</c>,
/// <c>allowExecute</c>): the phone names the asking widget ("pageId/widgetId") and the agent looks that widget's own
/// options up (<see cref="PanelWidgets.Find"/>); another widget's options do not count.
/// </para>
/// <para>
/// The phone never sends a path. The agent hands out a random id for each entry it lists and remembers which path it
/// stands for; the phone sends those ids back. A request with an id the agent did not give out (or has forgotten, after
/// a restart or because a lot of folders were opened since) gets "gone". There is no ".." to resolve and no text from a
/// request that reaches a file system call or a command line.
/// </para>
/// <para>
/// Open starts the system's default handler for a folder or a document, and refuses programs and scripts. Only Run starts
/// a program, with no arguments, and on Windows only for a few kinds (exe, com, bat, cmd, lnk); elsewhere only a file with
/// an execute permission bit. Both are limited to one start every <see cref="ActionGapMs"/> ms, and each is logged.
/// </para>
/// </summary>
public sealed class FileBrowser(ConfigStore config, ILogger<FileBrowser> log)
{
    public const string WidgetType = "filedial";

    /// <summary>Rows sent per request; the phone asks for the next page with an offset.</summary>
    internal const int PageSize = 200;
    /// <summary>A folder with more entries than this lists its first ones (the answer says so).</summary>
    internal const int MaxEntries = 5000;
    /// <summary>How many ids are remembered at once; the oldest are forgotten first.</summary>
    internal const int MaxKnown = 20_000;
    internal const int MaxTextBytes = 64 * 1024, MaxImageBytes = 2 << 20;
    internal const int ActionGapMs = 1500;

    /// <summary>Kinds of file that are programs or scripts: "open" refuses them, only "run" starts them.</summary>
    internal static readonly HashSet<string> ProgramTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".msi", ".msp", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta",
        ".scr", ".cpl", ".msc", ".lnk", ".url", ".reg", ".inf", ".pif", ".scf", ".sct", ".gadget", ".jar", ".sh", ".bash", ".zsh",
        ".run", ".appimage", ".desktop", ".command", ".pkg", ".dmg", ".deb", ".rpm", ".apk", ".py", ".pyw", ".pl", ".rb", ".app",
    };

    /// <summary>On Windows, "run" starts only these.</summary>
    internal static readonly HashSet<string> WindowsRunnable = new(StringComparer.OrdinalIgnoreCase) { ".exe", ".com", ".bat", ".cmd", ".lnk" };

    private static readonly Dictionary<string, string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp", [".bmp"] = "image/bmp",
    };

    private static readonly HashSet<string> TextTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".log", ".json", ".csv", ".tsv", ".xml", ".yaml", ".yml", ".toml", ".ini", ".cfg", ".conf", ".html", ".htm", ".css",
        ".js", ".ts", ".py", ".java", ".kt", ".cs", ".c", ".h", ".cpp", ".go", ".rs", ".sh", ".bat", ".ps1", ".sql", ".srt", ".tex",
    };

    private static readonly FileError NoWidget = new("nowidget", "This request does not come from a File dial widget on a page this phone shows");
    private static readonly FileError BrowseOff = new("off", "Turn on \"Let the phone browse files\" in this File dial widget's settings");
    private static readonly FileError PreviewOff = new("previewoff", "Turn on \"Let the phone read files\" in this File dial widget's settings");
    private static readonly FileError OpenOff = new("openoff", "Turn on \"Let the phone open files on the computer\" in this File dial widget's settings");
    private static readonly FileError ExecuteOff = new("executeoff", "Turn on \"Let the phone run programs\" in this File dial widget's settings");
    private static readonly FileError Gone = new("gone", "That file or folder is no longer there");
    private static readonly FileError Denied = new("denied", "This computer does not allow reading that");
    private static readonly FileError Unsupported = new("unsupported", "That file cannot be shown as text or a picture");
    private static readonly FileError IsProgram = new("program", "That is a program: it needs \"Let the phone run programs\" and Run, not Open");
    private static readonly FileError NotRunnable = new("notrunnable", "That file cannot be run from here");
    private static readonly FileError BusyError = new("busy", "Wait a moment before the next action");
    private static readonly FileError Failed = new("failed", "The computer could not start it");

    private sealed record Known(string Path, bool Dir);

    /// <summary>Guards the id tables and the clock of the last start; never held while touching the file system.</summary>
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Known> _byId = [];
    private readonly Dictionary<string, string> _idByPath = new(PathComparer);
    private readonly Queue<string> _order = new();
    private long _lastAction = -(1L << 40);

    private static StringComparer PathComparer => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Overridable for tests: where the starting list begins (name, full path).</summary>
    internal Func<IReadOnlyList<(string Name, string Path)>> Roots { get; init; } = DefaultRoots;
    /// <summary>Overridable for tests: the clock (ms).</summary>
    internal Func<long> Clock { get; init; } = () => Environment.TickCount64;
    /// <summary>Overridable for tests: starts the process (tests record it instead of starting anything).</summary>
    internal Action<ProcessStartInfo> StartProcess { get; init; } = psi => { using var p = Process.Start(psi); };

    /// <summary>The home folder, then every drive on Windows, or the root of the file system elsewhere.</summary>
    internal static IReadOnlyList<(string Name, string Path)> DefaultRoots()
    {
        var roots = new List<(string Name, string Path)>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home) && Directory.Exists(home)) roots.Add(("Home", home));
        if (OperatingSystem.IsWindows())
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try { if (drive.IsReady) roots.Add((drive.Name.TrimEnd('\\'), drive.Name)); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        else roots.Add(("/", "/"));
        return roots;
    }

    /// <summary>The File dial widgets on enabled pages: with none, the agent lists nothing.</summary>
    public bool Wanted() => config.Get().Widgets(enabledPagesOnly: true).Any(w => w.Type == WidgetType);

    private WidgetConfig? Asking(string? deviceId, string? widget) => PanelWidgets.Find(config.Get(), deviceId, widget, WidgetType);

    /// <summary>Null when the asking widget has <paramref name="option"/> on; otherwise why not.</summary>
    private FileError? Refusal(string? deviceId, string? widget, string option, FileError off)
    {
        var w = Asking(deviceId, widget);
        if (w is null) return NoWidget;
        return w.Bool(option) == true ? null : off;
    }

    private string Remember(string path, bool dir)
    {
        lock (_gate)
        {
            if (_idByPath.TryGetValue(path, out var existing))
            {
                _byId[existing] = new Known(path, dir);
                return existing;
            }
            var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
            _byId[id] = new Known(path, dir);
            _idByPath[path] = id;
            _order.Enqueue(id);
            while (_order.Count > MaxKnown)
            {
                var oldest = _order.Dequeue();
                if (_byId.Remove(oldest, out var forgotten)) _idByPath.Remove(forgotten.Path);
            }
            return id;
        }
    }

    private Known? Resolve(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (_gate) return _byId.GetValueOrDefault(id);
    }

    private bool TooSoon()
    {
        lock (_gate)
        {
            var now = Clock();
            if (now - _lastAction < ActionGapMs) return true;
            _lastAction = now;
            return false;
        }
    }

    private static bool IsDirectory(FileSystemInfo info)
    {
        try { return (info.Attributes & FileAttributes.Directory) != 0; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static long SizeOf(FileSystemInfo info)
    {
        try { return info is FileInfo f ? f.Length : 0; }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    private static long ModifiedOf(FileSystemInfo info)
    {
        try { return new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeSeconds(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException) { return 0; }
    }

    /// <summary>
    /// The entries of the folder <paramref name="id"/> stands for (folders first, then by name), or the starting list when
    /// there is no id. <paramref name="offset"/> picks the page.
    /// </summary>
    public (FileListing? Listing, FileError? Error) List(string? deviceId, string? widget, string? id, int offset)
    {
        var w = Asking(deviceId, widget);
        if (w is null) return (null, NoWidget);
        if (w.Bool("browse") != true) return (null, BrowseOff);
        offset = Math.Max(0, offset);
        if (string.IsNullOrEmpty(id))
        {
            var start = new List<FileEntryView>();
            foreach (var (name, path) in Roots()) start.Add(new FileEntryView(Remember(path, true), name, true, 0, 0));
            return (new FileListing(null, true, start.Count, false, 0, start), null);
        }
        if (Resolve(id) is not { Dir: true } folder) return (null, Gone);
        var items = new List<FileSystemInfo>();
        var truncated = false;
        try
        {
            // "show hidden" lifts the default skip of hidden and system entries (on Linux and macOS: names starting with a dot)
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                ReturnSpecialDirectories = false,
                AttributesToSkip = w.Bool("showHidden") == true ? 0 : FileAttributes.Hidden | FileAttributes.System,
            };
            foreach (var info in new DirectoryInfo(folder.Path).EnumerateFileSystemInfos("*", options))
            {
                if (items.Count >= MaxEntries) { truncated = true; break; }
                items.Add(info);
            }
        }
        catch (DirectoryNotFoundException) { return (null, Gone); }
        catch (UnauthorizedAccessException) { return (null, Denied); }
        catch (IOException) { return (null, Denied); }
        var rows = items.Select(i => (Info: i, Dir: IsDirectory(i)))
            .OrderByDescending(r => r.Dir).ThenBy(r => r.Info.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var page = rows.Skip(offset).Take(PageSize)
            .Select(r => new FileEntryView(Remember(r.Info.FullName, r.Dir), r.Info.Name, r.Dir, r.Dir ? 0 : SizeOf(r.Info), ModifiedOf(r.Info)))
            .ToList();
        return (new FileListing(id, false, rows.Count, truncated, offset, page), null);
    }

    /// <summary>
    /// What the phone may read of a file: the first <see cref="MaxTextBytes"/> bytes of a known kind of text file, a picture up to
    /// <see cref="MaxImageBytes"/>, or only its name and size for anything else. Needs "Let the phone read files".
    /// </summary>
    public (FilePreviewView? Preview, FileError? Error) Preview(string? deviceId, string? widget, string? id)
    {
        if (Refusal(deviceId, widget, "allowPreview", PreviewOff) is { } refused) return (null, refused);
        if (Resolve(id) is not { Dir: false } file) return (null, Gone);
        try
        {
            var info = new FileInfo(file.Path);
            if (!info.Exists) return (null, Gone);
            // a device or pipe could block a read for good
            if ((info.Attributes & FileAttributes.Device) != 0) return (null, Unsupported);
            var ext = info.Extension;
            if (ImageTypes.TryGetValue(ext, out var mime))
            {
                if (info.Length > MaxImageBytes) return (new FilePreviewView("image", info.Name, info.Length, null, mime, null, true), null);
                return (new FilePreviewView("image", info.Name, info.Length, null, mime, Convert.ToBase64String(File.ReadAllBytes(info.FullName)), false), null);
            }
            if (TextTypes.Contains(ext))
            {
                var buffer = new byte[(int)Math.Min(info.Length, MaxTextBytes)];
                var read = 0;
                using (var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    while (read < buffer.Length)
                    {
                        var n = stream.Read(buffer, read, buffer.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                }
                if (Array.IndexOf(buffer, (byte)0, 0, read) >= 0) return (null, Unsupported);
                return (new FilePreviewView("text", info.Name, info.Length, Encoding.UTF8.GetString(buffer, 0, read), null, null, info.Length > MaxTextBytes), null);
            }
            return (new FilePreviewView("none", info.Name, info.Length, null, null, null, false), null);
        }
        catch (UnauthorizedAccessException) { return (null, Denied); }
        catch (IOException) { return (null, Denied); }
    }

    private static bool Exists(Known k) => k.Dir ? Directory.Exists(k.Path) : File.Exists(k.Path);

    /// <summary>
    /// Opens a folder in the computer's file manager, or a document in its default program. Programs, scripts and macOS
    /// app bundles are refused here: they need <see cref="Execute"/>. Needs "Let the phone open files on the computer".
    /// </summary>
    public FileError? Open(string? deviceId, string? widget, string? id)
    {
        if (Refusal(deviceId, widget, "allowOpen", OpenOff) is { } refused) return refused;
        if (Resolve(id) is not { } target) return Gone;
        var bundle = target.Dir && target.Path.EndsWith(".app", StringComparison.OrdinalIgnoreCase);
        if (bundle || (!target.Dir && ProgramTypes.Contains(Path.GetExtension(target.Path)))) return IsProgram;
        if (!Exists(target)) return Gone;
        if (TooSoon()) return BusyError;
        // the option can be turned off while this ran: decide with the settings of now
        if (Refusal(deviceId, widget, "allowOpen", OpenOff) is { } again) return again;
        return Launch(target.Path, "open", direct: false);
    }

    /// <summary>
    /// Starts a program, with no arguments. On Windows only an exe, com, bat, cmd or lnk; elsewhere only a file with an execute
    /// permission bit. Needs "Let the phone run programs" (its own option, on top of nothing else: off by default).
    /// </summary>
    public FileError? Execute(string? deviceId, string? widget, string? id)
    {
        if (Refusal(deviceId, widget, "allowExecute", ExecuteOff) is { } refused) return refused;
        if (Resolve(id) is not { Dir: false } target || !File.Exists(target.Path)) return Gone;
        if (OperatingSystem.IsWindows() ? !WindowsRunnable.Contains(Path.GetExtension(target.Path)) : !HasExecuteBit(target.Path)) return NotRunnable;
        if (TooSoon()) return BusyError;
        if (Refusal(deviceId, widget, "allowExecute", ExecuteOff) is { } again) return again;
        return Launch(target.Path, "run", direct: true);
    }

    private static bool HasExecuteBit(string path)
    {
        if (OperatingSystem.IsWindows()) return false;
        try { return (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { return false; }
    }

    /// <summary>
    /// Hands <paramref name="path"/> (always an absolute path the agent itself listed) to the system. <paramref name="direct"/>
    /// runs the file itself; otherwise the system's opener gets it as its one argument, never through a shell.
    /// </summary>
    private FileError? Launch(string path, string action, bool direct)
    {
        try
        {
            var dir = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
            ProcessStartInfo psi;
            if (OperatingSystem.IsWindows())
            {
                psi = new ProcessStartInfo { FileName = path, UseShellExecute = true };
                if (!string.IsNullOrEmpty(dir)) psi.WorkingDirectory = dir;
            }
            else if (direct)
            {
                psi = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true };
                if (!string.IsNullOrEmpty(dir)) psi.WorkingDirectory = dir;
            }
            else
            {
                psi = new ProcessStartInfo(OperatingSystem.IsMacOS() ? "/usr/bin/open" : "xdg-open") { UseShellExecute = false, CreateNoWindow = true };
                psi.ArgumentList.Add(path);
            }
            StartProcess(psi);
            log.LogInformation("file {Action} from the phone: {Path}", action, path);
            return null;
        }
        catch (Exception ex)
        {
            log.LogWarning("could not {Action} {Path}: {Msg}", action, path, ex.Message);
            return Failed;
        }
    }
}
