using System.Text.Json;
using Microsoft.JSInterop;
using Physiquinator.Core.Services;

namespace Physiquinator.Wasm.Services;

/// <summary>
/// IAppPreferences backed by browser localStorage. Reads come from an
/// in-memory dictionary hydrated once by <see cref="Initialize"/> (called after
/// host build, before rendering). Writes go to localStorage immediately.
/// Keys are prefixed so only this app's entries are loaded.
/// </summary>
public sealed class WasmAppPreferences : InMemoryAppPreferences
{
    private const string Prefix = "physiquinator.pref.";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private IJSInProcessRuntime? _js;

    /// <summary>Must be called once the host is built, before first use.</summary>
    public void Initialize(IJSRuntime js)
    {
        // WebAssembly can invoke synchronous JavaScript directly. LocalStorage
        // is synchronous, so no promise plumbing is needed here.
        if (js is IJSInProcessRuntime inProcess)
        {
            _js = inProcess;
        }
        try
        {
            var json = _js?.Invoke<string>(
                "physiquinatorHelpers.readPrefEntries", Prefix);
            if (string.IsNullOrEmpty(json))
            {
                return;
            }
            var stored = JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions);
            if (stored == null)
            {
                return;
            }
            foreach (var (prefixedKey, value) in stored)
            {
                Values[prefixedKey[Prefix.Length..]] = value ?? string.Empty;
            }
        }
        catch
        {
            // Storage unavailable: fall back to in-memory defaults for this session.
        }
    }

    public override void Set(string key, string value)
    {
        Values[key] = value;
        WriteToStorage(key, value);
    }

    public override void Set(string key, bool value) => Set(key, value ? "true" : "false");

    private void WriteToStorage(string key, string value)
    {
        try
        {
            _js?.Invoke<object?>(
                "physiquinatorHelpers.writePrefEntry", Prefix + key, value);
        }
        catch
        {
            // Ignore write failures. The in-memory copy keeps this session working.
        }
    }
}
