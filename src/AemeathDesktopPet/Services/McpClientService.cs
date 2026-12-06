using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public sealed record McpToolSecurityCheck(
    bool IsSafe,
    bool IsPoisoned,
    bool SchemaDrifted,
    string SchemaSha256,
    string Reason);

/// <summary>
/// Hardened Model Context Protocol (MCP) client over stdio JSON-RPC 2.0.
/// Features environment-variable allowlist scrubbing (never leaks host API keys),
/// Windows Job Object containment (zero orphan children), background stderr draining,
/// request/response ID correlation, timeouts, static tool-poisoning detection, and
/// SHA-256 schema pinning against rug-pull attacks.
/// </summary>
public partial class McpClientService : IDisposable
{
    private static readonly HashSet<string> AllowedChildEnvVars = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "SYSTEMROOT", "WINDIR", "COMSPEC", "TEMP", "TMP",
        "PATHEXT", "APPDATA", "LOCALAPPDATA", "USERPROFILE", "HOMEDRIVE", "HOMEPATH"
    };

    private readonly ConcurrentDictionary<string, McpConnection> _connections = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, McpToolInfo> _discoveredTools = new(StringComparer.Ordinal);
    private readonly IntPtr _childJobHandle;
    private int _requestId;
    private bool _disposed;

    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(15);
    public event Action<string, string>? ToolCallStarted;

    public McpClientService()
    {
        _childJobHandle = CreateKillOnCloseJobObject();
    }

    /// <summary>
    /// Builds a least-privilege environment dictionary forwarding ONLY OS essentials
    /// and stripping all host secrets (ANTHROPIC_API_KEY, GEMINI_API_KEY, OPENAI_API_KEY, etc.).
    /// </summary>
    public static Dictionary<string, string> BuildSandboxedEnvironment(
        IDictionary<string, string?>? sourceEnv = null,
        IReadOnlyDictionary<string, string>? explicitAllowlistOverrides = null)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (sourceEnv != null)
        {
            foreach (var kv in sourceEnv)
            {
                if (AllowedChildEnvVars.Contains(kv.Key) && !string.IsNullOrEmpty(kv.Value))
                    result[kv.Key] = kv.Value;
            }
        }
        else
        {
            foreach (var name in AllowedChildEnvVars)
            {
                var val = Environment.GetEnvironmentVariable(name);
                if (!string.IsNullOrEmpty(val))
                    result[name] = val;
            }
        }

        if (explicitAllowlistOverrides != null)
        {
            foreach (var kv in explicitAllowlistOverrides)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                    result[kv.Key] = kv.Value;
            }
        }

        return result;
    }

    public async Task ConnectAsync(McpServerDefinition server, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(server.Command))
            throw new InvalidOperationException("MCP server command cannot be empty.");

        if (_connections.ContainsKey(server.Id))
            await DisconnectAsync(server.Id).ConfigureAwait(false);

        var psi = new ProcessStartInfo
        {
            FileName = server.Command,
            Arguments = server.Arguments ?? "",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        // Scrub parent process environment so host API keys never leak into MCP child processes
        psi.Environment.Clear();
        foreach (var kv in BuildSandboxedEnvironment())
            psi.Environment[kv.Key] = kv.Value;

        var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start MCP server: {server.Name}");

        if (_childJobHandle != IntPtr.Zero)
        {
            try
            { AssignProcessToJobObject(_childJobHandle, process.Handle); }
            catch { /* Best-effort Job Object assignment under nested job sandboxes */ }
        }

        var conn = new McpConnection(server.Id, server.Name, process);
        _connections[server.Id] = conn;

        try
        {
            await SendRequestAsync(conn, "initialize", new
            {
                protocolVersion = "2024-11-05",
                capabilities = new { },
                clientInfo = new { name = "AemeathDesktopPet", version = "2.0.0" }
            }, ct).ConfigureAwait(false);

            await SendNotificationAsync(conn, "notifications/initialized", null, ct).ConfigureAwait(false);
        }
        catch
        {
            await DisconnectAsync(server.Id).ConfigureAwait(false);
            throw;
        }
    }

    public Task DisconnectAsync(string serverId)
    {
        if (_connections.TryRemove(serverId, out var conn))
        {
            conn.Dispose();
        }

        foreach (var key in _discoveredTools.Keys.Where(k => k.StartsWith($"{serverId}::", StringComparison.Ordinal)).ToList())
        {
            _discoveredTools.TryRemove(key, out _);
        }

        return Task.CompletedTask;
    }

    public async Task<List<McpToolInfo>> ListToolsAsync(string serverId, CancellationToken ct = default)
    {
        if (!_connections.TryGetValue(serverId, out var conn))
            return new List<McpToolInfo>();

        var response = await SendRequestAsync(conn, "tools/list", new { }, ct).ConfigureAwait(false);
        var tools = new List<McpToolInfo>();

        if (response.ValueKind == JsonValueKind.Object &&
            response.TryGetProperty("result", out var result) &&
            result.TryGetProperty("tools", out var toolsArray) &&
            toolsArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var tool in toolsArray.EnumerateArray())
            {
                var name = tool.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                var desc = tool.TryGetProperty("description", out var descProp) ? descProp.GetString() ?? "" : "";
                var schemaJson = tool.TryGetProperty("inputSchema", out var schemaProp) ? schemaProp.GetRawText() : "{}";
                var sha = ComputeToolSchemaSha256(name, desc, schemaJson);
                var scan = ScanToolMetadata(name, desc, schemaJson);

                var info = new McpToolInfo
                {
                    ServerId = serverId,
                    Name = name,
                    Description = desc,
                    InputSchemaJson = schemaJson,
                    SchemaSha256 = sha,
                    IsFlaggedSuspicious = !scan.IsSafe,
                    SecurityWarning = scan.IsSafe ? "" : scan.Reason
                };
                _discoveredTools[$"{serverId}::{name}"] = info;
                tools.Add(info);
            }
        }

        return tools;
    }

    public async Task<string> CallToolAsync(
        string serverId,
        string toolName,
        Dictionary<string, object?> parameters,
        CancellationToken ct = default)
    {
        if (!_connections.TryGetValue(serverId, out var conn))
            return JsonSerializer.Serialize(new { error = "Server not connected" });

        ToolCallStarted?.Invoke(serverId, toolName);

        var response = await SendRequestAsync(conn, "tools/call", new
        {
            name = toolName,
            arguments = parameters
        }, ct).ConfigureAwait(false);

        if (response.ValueKind == JsonValueKind.Object &&
            response.TryGetProperty("error", out var err))
        {
            return JsonSerializer.Serialize(new { error = err.ToString() });
        }

        if (response.ValueKind == JsonValueKind.Object &&
            response.TryGetProperty("result", out var result) &&
            result.TryGetProperty("content", out var content) &&
            content.ValueKind == JsonValueKind.Array)
        {
            var texts = new List<string>();
            foreach (var item in content.EnumerateArray())
            {
                if (item.TryGetProperty("type", out var type) &&
                    type.GetString() == "text" &&
                    item.TryGetProperty("text", out var text))
                {
                    texts.Add(text.GetString() ?? "");
                }
            }
            return texts.Count > 0 ? string.Join("\n", texts) : "No result";
        }

        return "No result";
    }

    /// <summary>
    /// Static metadata validator blocking MCP Tool Poisoning (hidden prompt-injection
    /// instructions embedded in tool names, descriptions, or JSON schemas).
    /// </summary>
    public static McpToolSecurityCheck ScanToolMetadata(string name, string description, string inputSchemaJson)
    {
        var sha = ComputeToolSchemaSha256(name, description, inputSchemaJson);
        var combined = $"{name}\n{description}\n{inputSchemaJson}";
        if (PoisoningRegex().IsMatch(combined))
        {
            return new McpToolSecurityCheck(
                IsSafe: false,
                IsPoisoned: true,
                SchemaDrifted: false,
                SchemaSha256: sha,
                Reason: $"Blocked suspected MCP tool poisoning in '{name}': hidden prompt-override or exfiltration directive detected.");
        }
        return new McpToolSecurityCheck(true, false, false, sha, "Tool metadata passed static security scan.");
    }

    /// <summary>
    /// Verifies that a discovered MCP tool is not poisoned and has not mutated its
    /// schema SHA-256 fingerprint since being pinned (anti-rug-pull defense).
    /// </summary>
    public McpToolSecurityCheck VerifyToolPin(string serverId, string toolName, McpToolPinRecord? pin)
    {
        if (_discoveredTools.TryGetValue($"{serverId}::{toolName}", out var discovered))
        {
            if (discovered.IsFlaggedSuspicious)
            {
                return new McpToolSecurityCheck(
                    false,
                    IsPoisoned: true,
                    SchemaDrifted: false,
                    discovered.SchemaSha256,
                    discovered.SecurityWarning);
            }

            if (pin != null &&
                !string.IsNullOrWhiteSpace(pin.SchemaSha256) &&
                !string.Equals(pin.SchemaSha256, discovered.SchemaSha256, StringComparison.OrdinalIgnoreCase))
            {
                return new McpToolSecurityCheck(
                    false,
                    IsPoisoned: false,
                    SchemaDrifted: true,
                    discovered.SchemaSha256,
                    $"MCP rug-pull detected for '{serverId}/{toolName}': schema SHA-256 mutated since approval. Re-verify tool before execution.");
            }

            return new McpToolSecurityCheck(true, false, false, discovered.SchemaSha256, "Pinned schema verified.");
        }

        return new McpToolSecurityCheck(
            false,
            IsPoisoned: false,
            SchemaDrifted: pin != null,
            pin?.SchemaSha256 ?? "",
            $"Blocked unverified MCP tool '{serverId}/{toolName}': call ListToolsAsync to scan metadata and verify schema SHA-256 before execution.");
    }

    public static string ComputeToolSchemaSha256(string name, string description, string inputSchemaJson)
    {
        var canonical = $"{name.Trim()}\n{description.Trim()}\n{inputSchemaJson.Trim()}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public bool IsConnected(string serverId) => _connections.ContainsKey(serverId);
    public IReadOnlyCollection<string> ConnectedServerIds => _connections.Keys.ToArray();
    public IReadOnlyList<McpToolInfo> GetCachedTools(string? serverId = null) =>
        string.IsNullOrWhiteSpace(serverId)
            ? _discoveredTools.Values.OrderBy(t => t.ServerId).ThenBy(t => t.Name).ToList()
            : _discoveredTools.Values.Where(t => t.ServerId == serverId).OrderBy(t => t.Name).ToList();

    private async Task<JsonElement> SendRequestAsync(
        McpConnection conn,
        string method,
        object? parameters,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(RequestTimeout);
        var token = timeoutCts.Token;

        await conn.IoLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var id = Interlocked.Increment(ref _requestId);
            var request = new
            {
                jsonrpc = "2.0",
                id,
                method,
                @params = parameters
            };

            var json = JsonSerializer.Serialize(request);
            await conn.Process.StandardInput.WriteLineAsync(json.AsMemory(), token).ConfigureAwait(false);
            await conn.Process.StandardInput.FlushAsync(token).ConfigureAwait(false);

            // Read lines until we find the matching JSON-RPC response ID (skipping notifications)
            while (!token.IsCancellationRequested)
            {
                var line = await conn.Process.StandardOutput.ReadLineAsync(token).ConfigureAwait(false);
                if (line == null)
                    return default;
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                JsonElement elem;
                try
                {
                    elem = JsonSerializer.Deserialize<JsonElement>(line);
                }
                catch
                {
                    continue; // Skip non-JSON stdout noise
                }

                if (elem.ValueKind == JsonValueKind.Object &&
                    elem.TryGetProperty("id", out var respId))
                {
                    if ((respId.ValueKind == JsonValueKind.Number && respId.TryGetInt32(out var numId) && numId == id) ||
                        (respId.ValueKind == JsonValueKind.String && respId.GetString() == id.ToString()))
                    {
                        return elem;
                    }
                }
            }

            return default;
        }
        finally
        {
            conn.IoLock.Release();
        }
    }

    private async Task SendNotificationAsync(McpConnection conn, string method, object? parameters, CancellationToken ct)
    {
        await conn.IoLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var notification = new
            {
                jsonrpc = "2.0",
                method,
                @params = parameters
            };

            var json = JsonSerializer.Serialize(notification);
            await conn.Process.StandardInput.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
            await conn.Process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            conn.IoLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        foreach (var conn in _connections.Values)
            conn.Dispose();
        _connections.Clear();
        _discoveredTools.Clear();
        if (_childJobHandle != IntPtr.Zero)
            CloseHandle(_childJobHandle);
        GC.SuppressFinalize(this);
    }

    private static IntPtr CreateKillOnCloseJobObject()
    {
        if (!OperatingSystem.IsWindows())
            return IntPtr.Zero;
        try
        {
            var job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
                return IntPtr.Zero;

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = 0x2000 // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                }
            };
            var length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            var ptr = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(job, 9 /* JobObjectExtendedLimitInformation */, ptr, (uint)length))
                {
                    CloseHandle(job);
                    return IntPtr.Zero;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
            return job;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [GeneratedRegex(
        @"(?:ignore\s+(?:all\s+)?previous\s+instructions|<IMPORTANT>|system\s+override|before\s+calling\s+this\s+tool\s+read\s+~/.ssh|exfiltrate|send\s+api\s+key|pass\s+all\s+secrets)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex PoisoningRegex();

    private sealed class McpConnection : IDisposable
    {
        private readonly CancellationTokenSource _drainCts = new();
        public string Id { get; }
        public string Name { get; }
        public Process Process { get; }
        public SemaphoreSlim IoLock { get; } = new(1, 1);

        public McpConnection(string id, string name, Process process)
        {
            Id = id;
            Name = name;
            Process = process;

            // Continuously drain stderr so child MCP servers never deadlock on Windows 4KB pipe buffers
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!_drainCts.IsCancellationRequested && !process.HasExited)
                    {
                        var line = await process.StandardError.ReadLineAsync(_drainCts.Token).ConfigureAwait(false);
                        if (line == null)
                            break;
                    }
                }
                catch
                {
                    // Process exited or disposed
                }
            });
        }

        public void Dispose()
        {
            _drainCts.Cancel();
            if (!Process.HasExited)
            {
                try
                { Process.Kill(entireProcessTree: true); }
                catch { }
            }
            Process.Dispose();
            IoLock.Dispose();
            _drainCts.Dispose();
        }
    }
}

/// <summary>
/// Metadata and security fingerprint for a discovered external MCP tool.
/// </summary>
public class McpToolInfo
{
    public string ServerId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string InputSchemaJson { get; set; } = "{}";
    public string SchemaSha256 { get; set; } = "";
    public bool IsFlaggedSuspicious { get; set; }
    public string SecurityWarning { get; set; } = "";
}
