using System.Security.Cryptography;
using System.Text;

namespace R3Config.Svc;

// A chained SHA-256 over the log lines of one boot, from its SYS: Serial line
// to the line that logs an executable hash. RPCS3 prefixes every line with the
// time since the emulator started, so two boots do not share a record even
// when they log the same game at the same file offset. The log's first bytes
// cannot tell them apart: they are the same banner on every start.
// The live reader and the evidence collector both compute it, so the boot that
// was watched can be compared with the boot that supplied the evidence.
internal static class NclBootRecord
{
    public static byte[] Extend(byte[] state, string line)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(line);
        var text = Encoding.UTF8.GetBytes(line);
        var input = new byte[state.Length + text.Length];
        state.CopyTo(input, 0);
        text.CopyTo(input, state.Length);
        return SHA256.HashData(input);
    }

    public static string Compute(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        return Convert.ToHexString(lines.Aggregate(Array.Empty<byte>(), Extend));
    }
}
