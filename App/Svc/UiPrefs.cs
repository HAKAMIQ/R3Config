using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using R3Config.Lang;

namespace R3Config.Svc;

public static class UiPrefs
{
    private const string FileName = "ui.json";
    private const long MaxPreferencesBytes = 64L * 1024;

    private static readonly JsonSerializerOptions JsonOpt = new()
    {
        WriteIndented = true,
        MaxDepth = 16
    };

    public static string LoadLang() => LoadLang(null);

    // The path overloads exist for isolated failure-injection tests; the app
    // always uses the LocalAppData file, resolved inside the same try block.
    internal static string LoadLang(string? filePath)
    {
        try
        {
            var path = filePath ?? GetPath();
            if (!File.Exists(path))
            {
                return UiText.ArabLang;
            }

            var json = R3Bound.ReadUtf8(
                path,
                MaxPreferencesBytes,
                "R3Config UI preferences");
            var prefs = JsonSerializer.Deserialize<PrefData>(
                json,
                JsonOpt);

            return UiText.NormLang(prefs?.Lang);
        }
        // Oversized (InvalidDataException) and invalid UTF-8 (DecoderFallback)
        // files fail closed like SetSvc.Load; this runs in App.OnStartup, so an
        // escaping exception would stop every launch until ui.json is deleted.
        catch (Exception ex) when (
            ex is IOException or
            UnauthorizedAccessException or
            InvalidDataException or
            DecoderFallbackException or
            JsonException or
            NotSupportedException)
        {
            Trace.TraceWarning(
                $"R3Config UI preferences load failed: {ex.Message}");

            return UiText.ArabLang;
        }
    }

    public static void SaveLang(string lang) => SaveLang(lang, null);

    internal static void SaveLang(string lang, string? filePath)
    {
        string? tempPath = null;

        try
        {
            var path = filePath ?? GetPath();
            var directory = Path.GetDirectoryName(path);

            if (string.IsNullOrWhiteSpace(directory))
            {
                return;
            }

            Directory.CreateDirectory(directory);

            var prefs = new PrefData
            {
                Lang = UiText.NormLang(lang)
            };

            tempPath = Path.Combine(
                directory,
                $".{FileName}.{Guid.NewGuid():N}.tmp");

            using (var stream = new FileStream(
                       tempPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 16 * 1024,
                       FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(
                    stream,
                    prefs,
                    JsonOpt);
                stream.Flush(flushToDisk: true);
            }

            File.Move(
                tempPath,
                path,
                overwrite: true);

            tempPath = null;
        }
        catch (Exception ex) when (
            ex is IOException or
            UnauthorizedAccessException or
            JsonException or
            NotSupportedException)
        {
            if (!string.IsNullOrWhiteSpace(tempPath))
            {
                TryDel(tempPath);
            }

            Trace.TraceWarning(
                $"R3Config UI preferences save failed: {ex.Message}");
        }
    }

    private static string GetPath()
    {
        var root = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);

        return Path.Combine(
            root,
            "R3Config",
            FileName);
    }

    private static void TryDel(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private sealed class PrefData
    {
        [JsonPropertyName("lang")]
        public string? Lang { get; init; }

    }
}
