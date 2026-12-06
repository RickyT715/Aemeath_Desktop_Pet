using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using AemeathDesktopPet.Engine;
using AemeathDesktopPet.Interop;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public sealed record ContextCaptureResult(
    bool Succeeded,
    ContextAttachment? Attachment,
    string Message);

/// <summary>
/// Loop 2 service: explicit opt-in desktop context snapshots (active window UIA text,
/// explicit screenshot, clipboard, local file) with blacklist, DRM blocking,
/// PII/secret redaction, bounded TTL, and always-visible capture state notification.
/// </summary>
public sealed partial class ContextCaptureService
{
    private const int MaxExtractedChars = 4000;
    private const int MaxFileBytes = 32 * 1024;

    private readonly Func<ScreenAwarenessConfig> _getScreenConfig;
    private readonly EnvironmentDetector _environment;
    private readonly AssistantDatabase _db;
    private readonly ILocalOcrService _ocrService;
    private readonly List<ContextAttachment> _attachments = new();
    private readonly object _lock = new();

    public event Action? AttachmentsChanged;
    public event Action<bool, string>? CaptureStateChanged;

    public bool HasActiveContext
    {
        get
        {
            lock (_lock)
            {
                PurgeExpiredUnsafe();
                return _attachments.Count > 0;
            }
        }
    }

    public ContextCaptureService(
        Func<ScreenAwarenessConfig> getScreenConfig,
        EnvironmentDetector environment,
        AssistantDatabase db,
        ILocalOcrService? ocrService = null)
    {
        _getScreenConfig = getScreenConfig;
        _environment = environment;
        _db = db;
        _ocrService = ocrService ?? new WindowsNativeOcrService();
    }

    public IReadOnlyList<ContextAttachment> GetActiveAttachments()
    {
        lock (_lock)
        {
            PurgeExpiredUnsafe();
            return _attachments.ToArray();
        }
    }

    public void RemoveAttachment(string attachmentId)
    {
        lock (_lock)
        {
            _attachments.RemoveAll(a => a.Id == attachmentId);
            PurgeExpiredUnsafe();
        }
        NotifyStateChanged();
    }

    public void ClearAll(string reason = "User cleared context")
    {
        lock (_lock)
        {
            _attachments.Clear();
        }
        _db.AppendAudit("context_capture", "clear_all", "completed", reason);
        NotifyStateChanged();
    }

    public ContextCaptureResult CaptureActiveWindowUiaText(IntPtr excludeWindowHwnd = default)
    {
        var cfg = _getScreenConfig();
        if (cfg.EnableProtectedWindowCheck && _environment.HasProtectedWindowVisible())
        {
            _db.AppendAudit("context_capture", "window_uia", "blocked", "DRM-protected window visible");
            return new ContextCaptureResult(false, null, "Blocked: a DRM-protected window is currently visible.");
        }

        var hwnd = Win32Api.GetForegroundWindow();
        if (hwnd == IntPtr.Zero || (excludeWindowHwnd != IntPtr.Zero && hwnd == excludeWindowHwnd))
        {
            // When user clicks 'Window Text' inside CommandCenterWindow, fall back to the most recent external visible window in Z-order
            hwnd = FindMostRecentExternalWindow(excludeWindowHwnd);
        }

        if (hwnd == IntPtr.Zero)
        {
            return new ContextCaptureResult(false, null, "No external desktop window found to capture.");
        }

        var (processName, title) = GetWindowMetadata(hwnd);
        if (IsAppBlacklisted(processName, title, cfg.BlacklistedApps))
        {
            _db.AppendAudit("context_capture", "window_uia", "blocked", $"Blacklisted app: {processName}");
            return new ContextCaptureResult(false, null, $"Blocked by privacy blacklist ({processName}).");
        }

        CaptureStateChanged?.Invoke(true, $"Capturing {processName}...");
        try
        {
            var rawText = ExtractWindowTextViaUia(hwnd, processName, title);
            var (redacted, redactionCount) = RedactSensitiveText(rawText);

            var attachment = new ContextAttachment
            {
                Kind = "window_uia",
                SourceLabel = string.IsNullOrWhiteSpace(title) ? processName : $"{processName} — {Truncate(title, 48)}",
                TextContent = redacted,
                WasRedacted = redactionCount > 0,
                RedactionCount = redactionCount,
                CapturedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
            };

            AddAttachment(attachment);
            _db.AppendAudit("context_capture", "window_uia", "captured",
                $"{attachment.SourceLabel} (chars={redacted.Length}, redacted={redactionCount})");
            return new ContextCaptureResult(true, attachment, $"Attached window text from {attachment.SourceLabel}");
        }
        catch (Exception ex)
        {
            _db.AppendAudit("context_capture", "window_uia", "error", ex.GetType().Name);
            return new ContextCaptureResult(false, null, $"Window text capture failed: {ex.Message}");
        }
        finally
        {
            NotifyStateChanged();
        }
    }

    public ContextCaptureResult CaptureExplicitScreenshot(int maxWidth = 1280)
        => CaptureExplicitScreenshotAsync(maxWidth, runOfflineOcr: false).GetAwaiter().GetResult();

    public async Task<ContextCaptureResult> CaptureExplicitScreenshotAsync(
        int maxWidth = 1280,
        bool runOfflineOcr = true,
        byte[]? explicitImageBytes = null,
        CancellationToken ct = default)
    {
        var cfg = _getScreenConfig();
        if (explicitImageBytes == null && cfg.EnableProtectedWindowCheck && _environment.HasProtectedWindowVisible())
        {
            _db.AppendAudit("context_capture", "screenshot", "blocked", "DRM-protected window visible");
            return new ContextCaptureResult(false, null, "Blocked: a DRM-protected window is currently visible.");
        }

        var (processName, title) = _environment.GetForegroundAppInfo();
        if (explicitImageBytes == null && IsAppBlacklisted(processName, title, cfg.BlacklistedApps))
        {
            _db.AppendAudit("context_capture", "screenshot", "blocked", $"Blacklisted app: {processName}");
            return new ContextCaptureResult(false, null, $"Blocked by privacy blacklist ({processName}).");
        }

        CaptureStateChanged?.Invoke(true, "Capturing screenshot...");
        try
        {
            var effectiveWidth = cfg.EnablePrivacyDownscale
                ? Math.Min(maxWidth, Math.Max(320, cfg.PrivacyDownscaleMaxWidth))
                : maxWidth;

            // Capture full resolution BEFORE privacy downscaling when offline OCR is requested
            // so 1080p/4K text remains crisp for Windows.Media.Ocr while stored/sent images stay privacy-downscaled.
            byte[] ocrInputBytes;
            byte[] bytes;
            if (explicitImageBytes != null)
            {
                ocrInputBytes = explicitImageBytes;
                bytes = cfg.EnablePrivacyDownscale
                    ? ScreenCaptureService.DownscaleImageBytes(explicitImageBytes, effectiveWidth)
                    : explicitImageBytes;
            }
            else if (runOfflineOcr)
            {
                ocrInputBytes = ScreenCaptureService.CapturePrimaryScreen();
                bytes = ScreenCaptureService.DownscaleImageBytes(ocrInputBytes, effectiveWidth);
            }
            else
            {
                bytes = ScreenCaptureService.CaptureAndDownscale(effectiveWidth);
                ocrInputBytes = bytes;
            }

            var ocrText = "";
            var redactionCount = 0;
            if (runOfflineOcr)
            {
                var rawOcr = await _ocrService.RecognizeTextAsync(ocrInputBytes, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(rawOcr))
                {
                    var (redactedOcr, redCount) = RedactSensitiveText(rawOcr.Trim());
                    ocrText = TruncateHeadAndTail(redactedOcr, MaxExtractedChars);
                    redactionCount = redCount;
                }
            }

            var contentText = string.IsNullOrWhiteSpace(ocrText)
                ? $"Explicit screenshot attached ({bytes.Length / 1024} KB, foreground: {processName})."
                : $"[Offline Windows OCR]\n{ocrText}";

            var attachment = new ContextAttachment
            {
                Kind = "screenshot",
                SourceLabel = string.IsNullOrWhiteSpace(ocrText)
                    ? $"Screen snapshot ({effectiveWidth}px)"
                    : $"Screen snapshot + Offline OCR ({effectiveWidth}px)",
                ImageBytes = bytes,
                TextContent = contentText,
                WasRedacted = redactionCount > 0,
                RedactionCount = redactionCount,
                CapturedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
            };

            AddAttachment(attachment);
            _db.AppendAudit("context_capture", "screenshot", "captured",
                $"{bytes.Length} bytes, ocr_chars={ocrText.Length}, redacted={redactionCount}");
            var summary = string.IsNullOrWhiteSpace(ocrText)
                ? $"Attached screenshot ({bytes.Length / 1024} KB)"
                : $"Attached screenshot with offline OCR ({ocrText.Length} chars" +
                  (redactionCount > 0 ? $", {redactionCount} redacted)" : ")");
            return new ContextCaptureResult(true, attachment, summary);
        }
        catch (Exception ex)
        {
            _db.AppendAudit("context_capture", "screenshot", "error", ex.GetType().Name);
            return new ContextCaptureResult(false, null, $"Screenshot capture failed: {ex.Message}");
        }
        finally
        {
            NotifyStateChanged();
        }
    }

    public ContextCaptureResult AttachClipboardText(string? explicitTextOverride = null)
    {
        string raw;
        if (explicitTextOverride != null)
        {
            raw = explicitTextOverride;
        }
        else
        {
            try
            {
                if (!Clipboard.ContainsText())
                    return new ContextCaptureResult(false, null, "Clipboard does not contain text.");
                raw = Clipboard.GetText();
            }
            catch (Exception ex)
            {
                return new ContextCaptureResult(false, null, $"Clipboard temporarily unavailable: {ex.Message}");
            }
        }

        if (string.IsNullOrWhiteSpace(raw))
            return new ContextCaptureResult(false, null, "Clipboard text is empty.");

        var (redactedFull, redactionCount) = RedactSensitiveText(raw.Trim());
        var redacted = TruncateHeadAndTail(redactedFull, MaxExtractedChars);
        var attachment = new ContextAttachment
        {
            Kind = "clipboard",
            SourceLabel = "Clipboard",
            TextContent = redacted,
            WasRedacted = redactionCount > 0,
            RedactionCount = redactionCount,
            CapturedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
        };

        AddAttachment(attachment);
        _db.AppendAudit("context_capture", "clipboard", "captured",
            $"chars={redacted.Length}, redacted={redactionCount}");
        NotifyStateChanged();
        return new ContextCaptureResult(true, attachment,
            redactionCount > 0
                ? $"Attached clipboard text ({redactionCount} sensitive token(s) redacted)"
                : "Attached clipboard text");
    }

    public ContextCaptureResult AttachLocalFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new ContextCaptureResult(false, null, "Selected file does not exist.");

        FileInfo info;
        string raw;
        try
        {
            info = new FileInfo(filePath);
            using var fs = File.OpenRead(filePath);
            var len = (int)Math.Min(info.Length, MaxFileBytes);
            var buffer = new byte[len];
            var offset = 0;
            while (offset < len)
            {
                var read = fs.Read(buffer, offset, len - offset);
                if (read == 0)
                    break;
                offset += read;
            }
            raw = Encoding.UTF8.GetString(buffer, 0, offset);
        }
        catch (Exception ex)
        {
            return new ContextCaptureResult(false, null, $"Unable to read file: {ex.Message}");
        }

        var (redactedFull, redactionCount) = RedactSensitiveText(raw);
        var redacted = TruncateHeadAndTail(redactedFull, MaxExtractedChars);
        var attachment = new ContextAttachment
        {
            Kind = "file",
            SourceLabel = info.Name,
            TextContent = redacted,
            WasRedacted = redactionCount > 0,
            RedactionCount = redactionCount,
            CapturedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
        };

        AddAttachment(attachment);
        _db.AppendAudit("context_capture", "file", "captured",
            $"{info.Name} (chars={redacted.Length}, redacted={redactionCount})");
        NotifyStateChanged();
        return new ContextCaptureResult(true, attachment, $"Attached file '{info.Name}'");
    }

    /// <summary>
    /// Redacts ONLY multi-line complete and truncated PEM private key blocks before line-by-line
    /// classification so private key bodies never survive line splitting while preserving raw
    /// non-PEM tokens (e.g. currency amounts) for accurate pre-redaction L2 classification.
    /// </summary>
    internal static (string Redacted, int Count) RedactPemBlocks(string text)
    {
        if (string.IsNullOrEmpty(text))
            return ("", 0);

        var count = 0;
        var output = PemPrivateKeyRegex().Replace(text, _ =>
        {
            count++;
            return "[REDACTED_PRIVATE_KEY]";
        });
        output = TruncatedPemPrivateKeyRegex().Replace(output, _ =>
        {
            count++;
            return "[REDACTED_PRIVATE_KEY]";
        });
        return (output, count);
    }

    /// <summary>
    /// Redacts PII (emails, SSNs, phone numbers, password assignments) and API key/token patterns
    /// before context is attached, stored in conversation, or sent to any model.
    /// </summary>
    public static (string Redacted, int Count) RedactSensitiveText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return ("", 0);

        var count = 0;
        string ReplaceCounted(string input, Regex regex, string token)
        {
            return regex.Replace(input, _ =>
            {
                count++;
                return token;
            });
        }

        var output = text;
        output = ReplaceCounted(output, PemPrivateKeyRegex(), "[REDACTED_PRIVATE_KEY]");
        output = ReplaceCounted(output, TruncatedPemPrivateKeyRegex(), "[REDACTED_PRIVATE_KEY]");
        output = ReplaceCounted(output, DbCredentialUrlRegex(), "$1://[REDACTED_CREDENTIALS]@");
        output = ReplaceCounted(output, SecretTokenRegex(), "[REDACTED_SECRET]");
        output = ReplaceCounted(output, JsonSecretAssignRegex(), "\"$1\": \"[REDACTED_SECRET]\"");
        output = ReplaceCounted(output, PasswordAssignRegex(), "[REDACTED_PASSWORD]");
        output = ReplaceCounted(output, ChineseSecretAssignRegex(), "[REDACTED_SECRET]");
        output = ReplaceCounted(output, SsnRegex(), "[REDACTED_SSN]");
        output = ReplaceCounted(output, EmailRegex(), "[REDACTED_EMAIL]");
        output = ReplaceCounted(output, PhoneRegex(), "[REDACTED_PHONE]");
        output = ReplaceCounted(output, ChinaMobileRegex(), "[REDACTED_PHONE]");
        return (output, count);
    }

    private void AddAttachment(ContextAttachment attachment)
    {
        lock (_lock)
        {
            PurgeExpiredUnsafe();
            // Keep at most 4 explicit attachments in tray
            if (_attachments.Count >= 4)
                _attachments.RemoveAt(0);
            _attachments.Add(attachment);
        }
    }

    private void PurgeExpiredUnsafe()
    {
        var now = DateTime.UtcNow;
        _attachments.RemoveAll(a => a.IsExpired(now));
    }

    private void NotifyStateChanged()
    {
        AttachmentsChanged?.Invoke();
        var active = GetActiveAttachments();
        CaptureStateChanged?.Invoke(
            active.Count > 0,
            active.Count > 0 ? $"Context attached ({active.Count})" : "");
    }

    private static (string ProcessName, string Title) GetWindowMetadata(IntPtr hwnd)
    {
        var title = Win32Api.GetWindowTitle(hwnd);
        _ = Win32Api.GetWindowThreadProcessId(hwnd, out var pid);
        var processName = "";
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            processName = proc.ProcessName;
        }
        catch
        {
            // Ignore inaccessible process metadata
        }
        return (processName, title);
    }

    private static IntPtr FindMostRecentExternalWindow(IntPtr excludeWindowHwnd)
    {
        var ownPid = (uint)Environment.ProcessId;
        var shellWnd = Win32Api.GetShellWindow();
        var desktopWnd = Win32Api.GetDesktopWindow();
        var found = IntPtr.Zero;

        _ = Win32Api.EnumWindows((hwnd, lParam) =>
        {
            if (hwnd == excludeWindowHwnd || hwnd == shellWnd || hwnd == desktopWnd)
                return true;
            if (!Win32Api.IsWindowVisible(hwnd) || Win32Api.IsWindowCloaked(hwnd))
                return true;

            _ = Win32Api.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == ownPid || pid == 0)
                return true;

            var title = Win32Api.GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title))
                return true;

            found = hwnd;
            return false; // Z-order first external visible titled window
        }, IntPtr.Zero);

        return found;
    }

    private static string ExtractWindowTextViaUia(IntPtr hwnd, string processName, string title)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Window: {title} ({processName})");

        var root = AutomationElement.FromHandle(hwnd);
        if (root == null)
            return sb.ToString();

        var walker = TreeWalker.ControlViewWalker;
        WalkElement(walker, root, depth: 0, maxDepth: 4, sb);
        return Truncate(sb.ToString().Trim(), MaxExtractedChars);
    }

    private static void WalkElement(
        TreeWalker walker,
        AutomationElement element,
        int depth,
        int maxDepth,
        StringBuilder sb)
    {
        if (depth > maxDepth || sb.Length >= MaxExtractedChars)
            return;

        try
        {
            // Never read password inputs
            if (element.GetCurrentPropertyValue(AutomationElement.IsPasswordProperty) is true)
                return;

            var name = element.Current.Name;
            if (!string.IsNullOrWhiteSpace(name) && name.Length <= 300)
                sb.AppendLine(name.Trim());

            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var vpObj) && vpObj is ValuePattern vp)
            {
                var val = vp.Current.Value;
                if (!string.IsNullOrWhiteSpace(val) && !string.Equals(val, name, StringComparison.Ordinal))
                    sb.AppendLine(Truncate(val.Trim(), 500));
            }
            else if (element.TryGetCurrentPattern(TextPattern.Pattern, out var tpObj) && tpObj is TextPattern tp)
            {
                var docText = tp.DocumentRange.GetText(800);
                if (!string.IsNullOrWhiteSpace(docText))
                    sb.AppendLine(docText.Trim());
            }

            var child = walker.GetFirstChild(element);
            var visited = 0;
            while (child != null && visited < 40 && sb.Length < MaxExtractedChars)
            {
                WalkElement(walker, child, depth + 1, maxDepth, sb);
                child = walker.GetNextSibling(child);
                visited++;
            }
        }
        catch
        {
            // Ignore transient UIA element unavailable errors
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>
    /// Preserves both the opening header (60%) and trailing error/stack-trace tail (40%)
    /// when bounding oversized logs, files, or clipboard text (Claude Code / Codex Head+Tail rule).
    /// </summary>
    public static string TruncateHeadAndTail(string s, int max)
    {
        if (string.IsNullOrEmpty(s) || s.Length <= max)
            return s;
        if (max < 200)
            return s[..max];

        var omitted = s.Length - max;
        var marker = $"\n... [truncated ~{omitted} chars in middle; head & tail preserved] ...\n";
        var budget = max - marker.Length;
        var headLen = (int)(budget * 0.60);
        var tailLen = Math.Max(0, budget - headLen);
        return string.Concat(s.AsSpan(0, headLen), marker, s.AsSpan(s.Length - tailLen));
    }

    public static bool IsAppBlacklisted(string processName, string windowTitle, IEnumerable<string> rules)
    {
        var proc = (processName ?? "").Trim();
        var procExe = proc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? proc : $"{proc}.exe";
        var title = windowTitle ?? "";

        foreach (var rawRule in rules)
        {
            if (string.IsNullOrWhiteSpace(rawRule))
                continue;
            var rule = rawRule.Trim();
            var colon = rule.IndexOf(':');
            if (colon < 0)
            {
                if (proc.Equals(rule, StringComparison.OrdinalIgnoreCase) ||
                    procExe.Equals(rule, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else
            {
                var ruleProc = rule[..colon].Trim();
                var titlePattern = rule[(colon + 1)..].Trim().Trim('*');
                if ((proc.Equals(ruleProc, StringComparison.OrdinalIgnoreCase) ||
                     procExe.Equals(ruleProc, StringComparison.OrdinalIgnoreCase)) &&
                    !string.IsNullOrEmpty(titlePattern) &&
                    title.Contains(titlePattern, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    [GeneratedRegex(
        @"-----BEGIN\s+[A-Z0-9 ]{0,32}PRIVATE\s+KEY-----[\s\S]{0,32768}?-----END\s+[A-Z0-9 ]{0,32}PRIVATE\s+KEY-----",
        RegexOptions.Compiled,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex PemPrivateKeyRegex();

    [GeneratedRegex(
        @"-----BEGIN\s+[A-Z0-9 ]{0,32}PRIVATE\s+KEY-----(?:(?:\r?\n|\r)(?:[ \t]{0,8}(?:Proc-Type|DEK-Info|Version|Comment)\s*:[^\r\n]{0,128}|[ \t]{0,8}[A-Za-z0-9+/=]{4,128}[ \t]{0,8}|[ \t]{0,16})(?=\r?\n|\r|$)){0,256}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex TruncatedPemPrivateKeyRegex();

    [GeneratedRegex(
        @"\b(postgres(?:ql)?|mysql|mongodb(?:\+srv)?|redis|amqp)://[^:\s/@]+:[^@\s]+@",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex DbCredentialUrlRegex();

    [GeneratedRegex(
        @"(?:\b(?:sk-(?:ant-|proj-)?[A-Za-z0-9_\-]{12,}|sk_(?:live|test)_[A-Za-z0-9]{16,}|rk_(?:live|test)_[A-Za-z0-9]{16,}|whsec_[A-Za-z0-9]{16,}|AIza[0-9A-Za-z_\-]{20,}|ghp_[A-Za-z0-9]{20,}|gh[ousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{22,}|(?:AKIA|ASIA)[0-9A-Z]{16}|xox[baprs]-[0-9A-Za-z\-]{10,}|hf_[A-Za-z0-9]{20,}|ya29\.[0-9A-Za-z\-_]{20,}|eyJ[A-Za-z0-9_\-]{10,}\.eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}|Bearer\s+[A-Za-z0-9\._\-]{16,}|AEMEATH_CANARY_[A-Za-z0-9_\-]+)\b|https://hooks\.slack\.com/services/[A-Za-z0-9/]+|\bAccountKey=[A-Za-z0-9+/=]{32,}|\bsig=[A-Za-z0-9%+/=]{24,})",
        RegexOptions.Compiled)]
    private static partial Regex SecretTokenRegex();

    [GeneratedRegex(
        @"""(password|passwd|secret|api_?key|access_token|refresh_token|client_secret|private_key)""\s*:\s*""[^""]{4,}""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex JsonSecretAssignRegex();

    [GeneratedRegex(
        @"\b(?:password|passwd|pwd|api[_\s-]?key|aws_secret_access_key|secret|token)\s*(?:is|:|=)\s*\S+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex PasswordAssignRegex();

    [GeneratedRegex(
        @"(?:密码|口令|密钥|秘钥|私钥|令牌|验证码)\s*[:：=是为]\s*\S+",
        RegexOptions.Compiled)]
    private static partial Regex ChineseSecretAssignRegex();

    [GeneratedRegex(@"\b\d{3}[ \-]\d{2}[ \-]\d{4}\b", RegexOptions.Compiled)]
    private static partial Regex SsnRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.Compiled)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(?:\+?1[ \-]?)?\(?\d{3}\)?[ \-.]?\d{3}[ \-.]?\d{4}\b", RegexOptions.Compiled)]
    private static partial Regex PhoneRegex();

    [GeneratedRegex(@"(?<!\d)(?:\+?86[\s\-]?)?1[3-9]\d{9}(?!\d)", RegexOptions.Compiled)]
    private static partial Regex ChinaMobileRegex();
}
