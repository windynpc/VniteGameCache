using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace VniteGameCache.ControlPanel;

internal sealed class PlayerPreviewFiles(
    Func<string, string?>? device = null,
    Func<string, FileAttributes>? attributes = null)
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint QueryDosDevice(string name, StringBuilder target, int capacity);

    private static string? ResolveDevice(string drive)
    {
        var buffer = new StringBuilder(1024);
        return QueryDosDevice(drive, buffer, buffer.Capacity) == 0 ? null : buffer.ToString();
    }

    private static bool SafePart(string part) =>
        part.Length is > 0 and <= 255 && !part.EndsWith('.') && !part.EndsWith(' ') &&
        part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !Regex.IsMatch(part.Split('.')[0].TrimEnd(), @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³])$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Reject redirectors and all SUBST targets before even asking for drive type.
    internal static bool IsLocalDrive(string root, Func<string, string?>? resolve = null)
    {
        if (root.Length != 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\') return false;
        var target = (resolve ?? ResolveDevice)(root[..2]);
        return target != null && Regex.IsMatch(target, @"^\\Device\\HarddiskVolume[0-9]+\z") &&
            new DriveInfo(root).DriveType == DriveType.Fixed;
    }

    internal bool Check(string path, bool directory = false, bool allowMissing = false)
    {
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\') return false;
        var parts = path[3..].Split('\\');
        if (!parts.All(SafePart)) return false;
        var current = path[..3];
        if (!IsLocalDrive(current, device)) return false;
        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            FileAttributes flags;
            try { flags = (attributes ?? File.GetAttributes)(current); }
            catch (FileNotFoundException) { return allowMissing && i == parts.Length - 1; }
            catch (DirectoryNotFoundException) { return false; }
            if (flags.HasFlag(FileAttributes.ReparsePoint) ||
                flags.HasFlag(FileAttributes.Directory) != (directory || i < parts.Length - 1)) return false;
        }
        return true;
    }

    internal string? Executable(string cache, string relative)
    {
        relative = relative.Replace('/', '\\');
        if (string.IsNullOrWhiteSpace(cache) || !relative.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            !relative.Split('\\').All(SafePart)) return null;
        var path = Path.Combine(cache, relative);
        return Check(path) ? path : null;
    }

    internal Bitmap? Artwork(string covers, string vniteId, string gameId, string cache, string relative)
    {
        foreach (var id in new[] { vniteId, gameId }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{1,128}\z")) continue;
            try
            {
                var path = Path.Combine(covers, id + ".png");
                if (!Check(path)) continue;
                using var stream = File.OpenRead(path);
                if (stream.Length > 16 * 1024 * 1024) continue;
                using var image = Image.FromStream(stream, false, true);
                return new Bitmap(image);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                or ExternalException or OutOfMemoryException) { }
        }
        try
        {
            if (Executable(cache, relative) is not { } path) return null;
            using var icon = Icon.ExtractAssociatedIcon(path);
            using var bitmap = icon?.ToBitmap();
            return bitmap == null ? null : new Bitmap(bitmap);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or ExternalException or System.ComponentModel.Win32Exception) { return null; }
    }
}
