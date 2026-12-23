using System.Collections.Frozen;

namespace RemoteDeck.FileTransfer;

public static class SafePathValidator {
    private static readonly FrozenSet<string> WindowsReservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly char[] WindowsInvalidFileChars = ['<', '>', ':', '"', '|', '?', '*'];

    public static bool TryResolveSafePath(
        string rootDirectory,
        string relativePath,
        out string fullPath,
        out string errorReason,
        bool enforceWindowsNameRules = true) {

        fullPath = string.Empty;
        errorReason = string.Empty;

        if (string.IsNullOrWhiteSpace(rootDirectory)) {
            errorReason = "目标保存目录无效";
            return false;
        }

        if (string.IsNullOrWhiteSpace(relativePath)) {
            errorReason = "相对路径为空";
            return false;
        }

        if (relativePath.Contains('\0')) {
            errorReason = "路径包含非法空字符";
            return false;
        }

        // Reject UNC paths and rooted paths (both Windows and POSIX styles).
        if (relativePath.StartsWith("\\\\", StringComparison.Ordinal) ||
            relativePath.StartsWith("//", StringComparison.Ordinal) ||
            relativePath.StartsWith('/') ||
            relativePath.StartsWith('\\') ||
            Path.IsPathRooted(relativePath)) {
            errorReason = "不允许使用绝对路径或网络路径";
            return false;
        }

        // Reject Windows drive letters like "C:foo" or "C:\foo".
        if (relativePath.Length >= 2 && char.IsAsciiLetter(relativePath[0]) && relativePath[1] == ':') {
            errorReason = "不允许包含盘符路径";
            return false;
        }

        // Normalize separators to check segments consistently across OSes.
        string[] segments = relativePath.Split(['/', '\\'], StringSplitOptions.None);
        foreach (string seg in segments) {
            if (seg.Length == 0 || seg == ".") {
                continue;
            }

            if (seg == "..") {
                errorReason = "不允许路径穿越 (..)";
                return false;
            }

            if (enforceWindowsNameRules) {
                if (seg.IndexOfAny(WindowsInvalidFileChars) >= 0) {
                    errorReason = "文件名包含非法字符";
                    return false;
                }

                if (seg.EndsWith(' ') || seg.EndsWith('.')) {
                    errorReason = "文件名不能以空格或点结尾";
                    return false;
                }

                string stem = Path.GetFileNameWithoutExtension(seg);
                if (WindowsReservedNames.Contains(stem)) {
                    errorReason = "文件名使用了系统保留名称";
                    return false;
                }
            }
        }

        string normalizedRelative = string.Join(Path.DirectorySeparatorChar, segments.Where(s => s.Length > 0 && s != "."));
        if (normalizedRelative.Length == 0) {
            errorReason = "路径不含有效文件名";
            return false;
        }

        string fullRoot = Path.GetFullPath(rootDirectory);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar)) {
            fullRoot += Path.DirectorySeparatorChar;
        }

        string candidate = Path.GetFullPath(normalizedRelative, fullRoot);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (!candidate.StartsWith(fullRoot, comparison)) {
            errorReason = "目标路径超出允许的保存目录";
            return false;
        }

        // Reject symlinks/reparse points on existing target or parent chain.
        if (IsReparsePointOrSymlink(candidate)) {
            errorReason = "不允许写入符号链接";
            return false;
        }

        fullPath = candidate;
        return true;
    }

    public static string GenerateUniquePath(string desiredFullPath) {
        if (!File.Exists(desiredFullPath)) {
            return desiredFullPath;
        }

        string dir = Path.GetDirectoryName(desiredFullPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(desiredFullPath);
        string ext = Path.GetExtension(desiredFullPath);

        for (int i = 1; i < 10000; i++) {
            string candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) {
                return candidate;
            }
        }

        return Path.Combine(dir, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    private static bool IsReparsePointOrSymlink(string path) {
        try {
            if (!File.Exists(path) && !Directory.Exists(path)) {
                return false;
            }

            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        } catch {
            return false;
        }
    }
}
