using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using R3Config.Svc;

namespace R3Config.Tests;

// Golden characterization of HCanCat.ReadText (cyclomatic complexity 33 in
// Core/Svc/Patch/HCan.cs) over the shipped App/Data/can.yml. The parsed
// catalog is serialized and hashed; it must also be stable across line-ending
// form. HCanaryPatchAuthoringService.Validate keeps its rule-by-rule tests in
// HCanT. R3_GOLDEN_PRINT=1 prints the current values instead of failing.
internal static class HCanCatGoldenT
{
    private const string ExpectedSha256 = "919EF3B0B1E611B9B2E148F06C075A9B6BF0A6F5B853A31F7364ECBAA9EEABD7";

    public static void Run()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Data", "can.yml");
        var text = File.ReadAllText(path);
        var reader = new HCanCat();
        var result = reader.ReadText(text, "can.yml");
        var crlf = reader.ReadText(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal), "can.yml");

        var json = JsonSerializer.Serialize(result);
        var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
        Check(result.IsOk, "H-Canary golden: the shipped can.yml must read without errors.");
        Check(JsonSerializer.Serialize(crlf) == json, "H-Canary golden: CRLF line endings must not change the parsed catalog.");

        if (Environment.GetEnvironmentVariable("R3_GOLDEN_PRINT") == "1")
        {
            Console.WriteLine($"H-Canary golden: sha256={sha} bytes={json.Length}");
            return;
        }

        Check(sha == ExpectedSha256, $"H-Canary golden: catalog reader output changed (SHA-256 {sha}).");
        Console.WriteLine("H-Canary catalog reader golden PASS (shipped can.yml, LF/CRLF stable, SHA-256 pinned).");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
