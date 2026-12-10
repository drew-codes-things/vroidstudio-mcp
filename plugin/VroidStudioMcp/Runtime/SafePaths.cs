using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace VroidStudioMcp;

public static class SafePaths
{
    public const string DefaultFolderName = "VRoidStudioMcp";

    public static bool TryResolve(string path, out string dosPath, out string error)
    {
        dosPath = null;
        error = null;
        if (string.IsNullOrWhiteSpace(path)) { error = "path is empty"; return false; }
        if (path.Any(char.IsControl)) { error = "path contains control characters"; return false; }
        var converted = WinePaths.ToDos(path.Trim());
        if (converted.StartsWith(@"\\", StringComparison.Ordinal)) { error = "network and device paths are not allowed"; return false; }
        if (!Path.IsPathFullyQualified(converted)) { error = $"'{path}' must be an absolute path"; return false; }
        if (converted.IndexOf(':', 2) >= 0) { error = "alternate data streams are not allowed"; return false; }
        string full;
        try { full = Path.GetFullPath(converted); }
        catch (Exception e) { error = $"invalid path: {e.Message}"; return false; }
        var root = Roots().FirstOrDefault(r => IsInside(full, r));
        if (root == null)
        {
            error = $"'{path}' is outside the allowed folders ({string.Join(", ", Roots().Select(WinePaths.ToHost))}); " +
                    "change allowed_roots in the servers config to permit another folder";
            return false;
        }
        if (HasReparsePoint(full, root)) { error = "paths that pass through a link are not allowed"; return false; }
        if (FileOps.IsRegularFile(full) && ResolvesOutside(full))
        { error = "the file resolves to a location outside the allowed folders (a link)"; return false; }
        dosPath = full;
        return true;
    }

    private const uint FinalPathBufferChars = 4096;
    private const string ExtendedPrefix = @"\\?\";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(IntPtr handle, StringBuilder buffer, uint length, uint flags);

    private static bool ResolvesOutside(string full)
    {
        try
        {
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new StringBuilder((int)FinalPathBufferChars);
            var length = GetFinalPathNameByHandleW(stream.SafeFileHandle.DangerousGetHandle(), buffer, FinalPathBufferChars, 0);
            if (length == 0 || length >= FinalPathBufferChars) return false;
            var final = buffer.ToString();
            if (final.StartsWith(ExtendedPrefix, StringComparison.Ordinal)) final = final.Substring(ExtendedPrefix.Length);
            if (final.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase)) return true;
            var comparable = Path.GetFullPath(final);
            return !Roots().Any(r => IsInside(comparable, r) || IsInside(comparable, Path.GetFullPath(WinePaths.ToDos(WinePaths.ToHost(r)))));
        }
        catch (Exception) { return false; }
    }

    private const string DevFolderName = "dev-output";
    private const string StagingPrefix = ".vroidmcp-";
    private const int MaxDevNameLength = 96;

    public static string DevFile(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxDevNameLength || name == "." || name == ".."
            || name.Any(c => !(IsPlainNameChar(c) || c == '.' || c == '_' || c == '-')))
            throw new ArgumentException($"'{name}' is not a plain file name");
        var root = Roots().FirstOrDefault() ?? throw new InvalidOperationException("no allowed folder is configured");
        var folder = Path.Combine(root, DevFolderName);
        if (!TryResolve(Path.Combine(folder, name), out var resolved, out var error)) throw new ArgumentException(error);
        Directory.CreateDirectory(folder);
        return resolved;
    }

    private static bool IsPlainNameChar(char c)
        => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');

    public static string StagingSibling(string dosPath)
        => Path.Combine(Path.GetDirectoryName(dosPath), StagingPrefix + Guid.NewGuid().ToString("N") + Path.GetExtension(dosPath));

    public static bool TryRefuseLinkedTarget(string dosPath, out string error)
    {
        error = null;
        try
        {
            if (!File.Exists(dosPath) && !Directory.Exists(dosPath) && new FileInfo(dosPath).LinkTarget == null) return true;
            var info = new FileInfo(dosPath);
            if (info.LinkTarget != null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            { error = "the target is a link; remove it or choose another name"; return false; }
        }
        catch (Exception e) { error = $"cannot inspect the target: {e.Message}"; return false; }
        return true;
    }

    public static void Commit(string stagingPath, string finalPath, bool overwrite)
    {
        if (!TryRefuseLinkedTarget(finalPath, out var error)) throw new IOException(error);
        File.Move(stagingPath, finalPath, overwrite);
    }

    public static void WriteAtomic(string finalPath, byte[] data, bool overwrite)
    {
        var staging = StagingSibling(finalPath);
        try
        {
            File.WriteAllBytes(staging, data);
            Commit(staging, finalPath, overwrite);
        }
        finally
        {
            if (File.Exists(staging)) File.Delete(staging);
        }
    }

    public static void WriteAtomicText(string finalPath, string text, bool overwrite)
        => WriteAtomic(finalPath, new System.Text.UTF8Encoding(false).GetBytes(text), overwrite);

    public static bool TryTemporaryPng(out string dosPath, out string error)
    {
        dosPath = null;
        var root = Roots().FirstOrDefault(Directory.Exists);
        if (root == null) { error = "no allowed folder exists to hold a temporary preview"; return false; }
        dosPath = Path.Combine(root, StagingPrefix + "preview-" + Guid.NewGuid().ToString("N") + ".png");
        error = null;
        return true;
    }

    private const int SweepDepth = 4;
    private static readonly TimeSpan SweepMinimumAge = TimeSpan.FromMinutes(10);

    public static void SweepStaging()
    {
        foreach (var root in Roots()) SweepFolder(root, SweepDepth);
    }

    private static void SweepFolder(string folder, int depth)
    {
        if (depth < 0) return;
        IEnumerable<string> files, folders;
        try
        {
            if (!Directory.Exists(folder)) return;
            files = Directory.EnumerateFiles(folder, StagingPrefix + "*").ToList();
            folders = Directory.EnumerateDirectories(folder).ToList();
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return; }
        foreach (var stale in files)
        {
            try
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(stale) > SweepMinimumAge) File.Delete(stale);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }
        foreach (var child in folders)
        {
            try
            {
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                SweepFolder(child, depth - 1);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }
    }

    private const System.Text.RegularExpressions.RegexOptions PathPatternOptions =
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase;

    private static readonly System.Text.RegularExpressions.Regex HomePrefix = new(
        @"^(?:/var/home|/home|/Users|[A-Za-z]:[\\/]+(?:Users|home))[\\/]+[^/\\]+", PathPatternOptions);

    private static readonly System.Text.RegularExpressions.Regex PrefixUserFolder = new(
        @"(?<=[\\/]users[\\/])[^/\\]+", PathPatternOptions);

    public static string DisplayRoot(string hostPath)
    {
        var documents = hostPath.IndexOf("/Documents/", StringComparison.Ordinal);
        if (documents >= 0 && !hostPath.Contains("/.var/")) return "<Documents>" + hostPath.Substring(documents + "/Documents".Length);
        return PrefixUserFolder.Replace(HomePrefix.Replace(hostPath, "~"), "<user>");
    }

    public static IReadOnlyList<string> Roots()
    {
        var configured = ServerSettings.AllowedRoots;
        var candidates = configured.Count > 0 ? configured : DefaultRoots();
        var roots = new List<string>();
        foreach (var candidate in candidates)
        {
            try
            {
                var converted = WinePaths.ToDos(candidate);
                if (Path.IsPathFullyQualified(converted) && !roots.Contains(Path.GetFullPath(converted))) roots.Add(Path.GetFullPath(converted));
            }
            catch (Exception) { }
        }
        return roots;
    }

    private static IEnumerable<string> DefaultRoots()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrEmpty(documents)) yield return Path.Combine(documents, DefaultFolderName);
        foreach (var home in HomeCandidates())
            yield return Path.Combine(home, "Documents", DefaultFolderName);
        yield return Path.Combine(BepInEx.Paths.GameRootPath, DefaultFolderName);
    }

    private static IEnumerable<string> HomeCandidates()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var raw = new[]
        {
            Environment.GetEnvironmentVariable("HOME"),
            Environment.GetEnvironmentVariable("WINEHOMEDIR")?.Replace(@"\??\", ""),
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("USER")) ? null : "/home/" + Environment.GetEnvironmentVariable("USER"),
        };
        foreach (var candidate in raw)
            if (!string.IsNullOrEmpty(candidate) && seen.Add(candidate)) yield return candidate;
    }

    private static bool IsInside(string full, string root)
    {
        var prefix = root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var comparison = WinePaths.IsWine ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (WinePaths.IsWine && full.Length > 0 && prefix.Length > 0 && char.ToUpperInvariant(full[0]) == char.ToUpperInvariant(prefix[0]))
            full = char.ToUpperInvariant(full[0]) + full.Substring(1);
        if (WinePaths.IsWine && prefix.Length > 0) prefix = char.ToUpperInvariant(prefix[0]) + prefix.Substring(1);
        return full.StartsWith(prefix, comparison);
    }

    private static bool HasReparsePoint(string full, string root)
    {
        var current = full;
        while (current != null && IsInside(current, root))
        {
            try
            {
                if ((File.Exists(current) || Directory.Exists(current))
                    && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
            }
            catch (Exception) { return true; }
            current = Path.GetDirectoryName(current);
        }
        return false;
    }
}
