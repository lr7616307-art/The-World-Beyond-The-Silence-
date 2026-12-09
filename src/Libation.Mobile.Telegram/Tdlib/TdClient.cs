using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Libation.Mobile.Core;

namespace Libation.Mobile.Telegram.Tdlib;

/// <summary>An error answer from TDLib (the same codes and texts Telegram uses, such as PHONE_CODE_INVALID).</summary>
internal sealed class TdException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

internal static class TdNative
{
    private const string Lib = "tdjson";
    [DllImport(Lib, EntryPoint = "td_create_client_id")] public static extern int CreateClientId();
    [DllImport(Lib, EntryPoint = "td_send")] public static extern void Send(int clientId, IntPtr request);
    [DllImport(Lib, EntryPoint = "td_receive")] public static extern IntPtr Receive(double timeout);
    [DllImport(Lib, EntryPoint = "td_execute")] public static extern IntPtr Execute(IntPtr request);
}

/// <summary>
/// One TDLib client over its JSON interface. Requests are matched to answers with "@extra";
/// everything else is an update. TDLib keeps the login, connection and message database itself.
/// Note: TDLib writes 64-bit numbers as JSON strings; use <see cref="Td.Long"/> to read them.
/// </summary>
internal sealed class TdClient
{
    private static readonly ConcurrentDictionary<int, TdClient> Clients = new();
    private static int _loopStarted;
    private static int _verbosity = -1;

    private readonly int _id;
    private long _extra;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();

    /// <summary>Every update TDLib sends (called on the receive thread; keep handlers quick).</summary>
    public event Action<JsonElement>? Update;

    private TdClient(int id) => _id = id;

    public static TdClient Create(Action<JsonElement> onUpdate)
    {
        if (Interlocked.Exchange(ref _verbosity, 1) == -1)
        {
            // Keep TDLib quiet: errors only.
            var ptr = Marshal.StringToCoTaskMemUTF8("{\"@type\":\"setLogVerbosityLevel\",\"new_verbosity_level\":1}");
            try { TdNative.Execute(ptr); } finally { Marshal.FreeCoTaskMem(ptr); }
        }
        var client = new TdClient(TdNative.CreateClientId());
        client.Update += onUpdate; // attached before the first request, so no early update is missed
        Clients[client._id] = client;
        if (Interlocked.Exchange(ref _loopStarted, 1) == 0)
            new Thread(ReceiveLoop) { IsBackground = true, Name = "tdlib-receive" }.Start();
        // TDLib starts working once it receives its first request.
        client.Post(Td.Request("getOption", ("name", "version")));
        return client;
    }

    private static void ReceiveLoop()
    {
        while (true)
        {
            try
            {
                var ptr = TdNative.Receive(10.0);
                if (ptr == IntPtr.Zero) continue;
                var json = Marshal.PtrToStringUTF8(ptr);
                if (string.IsNullOrEmpty(json)) continue;
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement.Clone();
                var clientId = root.TryGetProperty("@client_id", out var cid) ? cid.GetInt32() : 0;
                if (Clients.TryGetValue(clientId, out var client)) client.Dispatch(root);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("tdlib receive: " + ex.GetType().Name + ": " + ex.Message);
            }
        }
    }

    private void Dispatch(JsonElement root)
    {
        if (root.TryGetProperty("@extra", out var extra) && extra.GetString() is { } key && _pending.TryRemove(key, out var tcs))
        {
            if (Td.Type(root) == "error")
                tcs.TrySetException(new TdException(root.TryGetProperty("code", out var c) ? c.GetInt32() : 0, Td.Str(root, "message")));
            else tcs.TrySetResult(root);
            return;
        }
        try { Update?.Invoke(root); }
        catch (Exception ex) { DiagnosticLog.Write("tdlib update handler: " + ex.GetType().Name + ": " + ex.Message); }
    }

    private void Post(Dictionary<string, object?> request)
    {
        var ptr = Marshal.StringToCoTaskMemUTF8(Td.Serialize(request));
        try { TdNative.Send(_id, ptr); } finally { Marshal.FreeCoTaskMem(ptr); }
    }

    /// <summary>Sends a request and waits for TDLib's answer (or its error).</summary>
    public Task<JsonElement> SendAsync(Dictionary<string, object?> request, CancellationToken cancellationToken = default)
    {
        var key = Interlocked.Increment(ref _extra).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[key] = tcs;
        request["@extra"] = key;
        try { Post(request); }
        catch { _pending.TryRemove(key, out _); throw; }
        if (cancellationToken.CanBeCanceled)
            cancellationToken.Register(() => { if (_pending.TryRemove(key, out var t)) t.TrySetCanceled(cancellationToken); });
        return tcs.Task;
    }

    public void Detach() => Clients.TryRemove(_id, out _);
}

/// <summary>Tiny JSON helpers: no reflection, so nothing here depends on trimming.</summary>
internal static class Td
{
    public static Dictionary<string, object?> Request(string type, params (string Key, object? Value)[] fields)
    {
        var d = new Dictionary<string, object?> { ["@type"] = type };
        foreach (var (k, v) in fields) d[k] = v;
        return d;
    }

    public static Dictionary<string, object?> Obj(string type, params (string Key, object? Value)[] fields) => Request(type, fields);

    public static string Serialize(object? value)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream)) Write(w, value);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void Write(Utf8JsonWriter w, object? value)
    {
        switch (value)
        {
            case null: w.WriteNullValue(); break;
            case string s: w.WriteStringValue(s); break;
            case bool b: w.WriteBooleanValue(b); break;
            case int i: w.WriteNumberValue(i); break;
            case long l: w.WriteStringValue(l.ToString(System.Globalization.CultureInfo.InvariantCulture)); break; // TDLib reads int64 from strings
            case double d: w.WriteNumberValue(d); break;
            case Dictionary<string, object?> map:
                w.WriteStartObject();
                foreach (var (k, v) in map) { w.WritePropertyName(k); Write(w, v); }
                w.WriteEndObject();
                break;
            case System.Collections.IEnumerable list:
                w.WriteStartArray();
                foreach (var item in list) Write(w, item);
                w.WriteEndArray();
                break;
            default: w.WriteStringValue(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)); break;
        }
    }

    public static string Type(JsonElement e) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("@type", out var t) ? t.GetString() ?? string.Empty : string.Empty;

    public static string Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    /// <summary>64-bit numbers arrive as strings; small ones as numbers.</summary>
    public static long Long(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return 0;
        return v.ValueKind switch
        {
            JsonValueKind.String => long.TryParse(v.GetString(), out var l) ? l : 0,
            JsonValueKind.Number => v.TryGetInt64(out var n) ? n : 0,
            _ => 0
        };
    }

    public static int Int(JsonElement e, string name) => (int)Long(e, name);

    public static bool Bool(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    public static JsonElement Get(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    public static bool Has(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    public static IEnumerable<JsonElement> Items(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray() : Enumerable.Empty<JsonElement>();

    /// <summary>Telegram's server id is the high part of TDLib's message id.</summary>
    public static long ToServerMessageId(long tdId) => tdId >> 20;
    public static long ToTdMessageId(long serverId) => serverId << 20;

    /// <summary>The chat number the catalogue has always used (positive for people, groups and channels alike).</summary>
    public static long ToCatalogueChatId(long tdChatId)
        => tdChatId > 0 ? tdChatId : tdChatId <= -1_000_000_000_000L ? -tdChatId - 1_000_000_000_000L : -tdChatId;
}
