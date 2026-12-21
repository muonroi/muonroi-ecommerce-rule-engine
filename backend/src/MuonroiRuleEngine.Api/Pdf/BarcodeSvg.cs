using System.Net;
using System.Text;

namespace MuonroiRuleEngine.Api.Pdf;

/// <summary>
/// Real barcode / QR encoders rendered as inline SVG for PDF Studio blocks.
/// Muonroi.Pdf (building-block) has no barcode/QR encoder, so these are
/// implemented here from the symbology specs:
///  - Code 128 subset B (printable ASCII), mod-103 checksum, quiet zones.
///  - QR Code byte mode, error-correction level M, versions 1-10
///    (Reed-Solomon over GF(256), standard mask penalty selection).
/// Both return SVG markup with black modules on white; callers embed it in
/// the sanitized HTML fed to Muonroi.Pdf. Payloads are never injected as
/// markup: the caption is HTML-escaped and modules are pure geometry.
/// </summary>
public static class BarcodeSvg
{
    // ── Code 128 ────────────────────────────────────────────────────────────
    // Bar/space width patterns for code values 0..106 (stop = 106, 7 widths).
    private static readonly string[] Code128Widths =
    [
        "212222","222122","222221","121223","121322","131222","122213","122312","132212","221213",
        "221312","231212","112232","122132","122231","113222","123122","123221","223211","221132",
        "221231","213212","223112","312131","311222","321122","321221","312212","322112","322211",
        "212123","212321","232121","111323","131123","131321","112313","132113","132311","211313",
        "231113","231311","112133","112331","132131","113123","113321","133121","313121","211331",
        "231131","213113","213311","213131","311123","311321","331121","312113","312311","332111",
        "314111","221411","431111","111224","111422","121124","121421","141122","141221","112214",
        "112412","122114","122411","142112","142211","241211","221114","413111","241112","134111",
        "111242","121142","121241","114212","124112","124211","411212","421112","421211","212141",
        "214121","412121","111143","111341","131141","114113","114311","411113","411311","113141",
        "114131","311141","411131","211412","211214","211232","2331112"
    ];

    /// <summary>Code values for a Code 128-B payload: [start B, data…, checksum, stop].</summary>
    public static int[] Code128Values(string payload)
    {
        if (string.IsNullOrEmpty(payload))
            throw new ArgumentException("Barcode payload must not be empty.", nameof(payload));
        var values = new List<int> { 104 }; // Start B
        foreach (char c in payload)
        {
            if (c is < ' ' or > '~')
                throw new ArgumentException(
                    $"Code 128-B cannot encode character U+{(int)c:X4}; use printable ASCII.",
                    nameof(payload));
            values.Add(c - ' ');
        }
        int checksum = values[0];
        for (int i = 1; i < values.Count; i++) checksum += i * values[i];
        values.Add(checksum % 103);
        values.Add(106); // Stop
        return [.. values];
    }

    /// <summary>Module widths (alternating bar/space, starting with a bar).</summary>
    public static int[] Code128Modules(string payload) =>
        Code128Values(payload)
            .SelectMany(v => Code128Widths[v].Select(d => d - '0'))
            .ToArray();

    public static string Code128Svg(string payload, int moduleWidth = 2, int height = 56,
        bool showCaption = true)
    {
        int[] modules = Code128Modules(payload);
        int quiet = 10;
        int totalModules = modules.Sum() + quiet * 2;
        int width = totalModules * moduleWidth;
        int captionHeight = showCaption ? 16 : 0;
        var sb = new StringBuilder();
        sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" " +
                  $"height=\"{height + captionHeight}\" viewBox=\"0 0 {width} {height + captionHeight}\" " +
                  $"role=\"img\" aria-label=\"{WebUtility.HtmlEncode(payload)}\">");
        sb.Append($"<rect x=\"0\" y=\"0\" width=\"{width}\" height=\"{height + captionHeight}\" fill=\"#ffffff\"/>");
        int x = quiet * moduleWidth;
        for (int i = 0; i < modules.Length; i++)
        {
            int w = modules[i] * moduleWidth;
            if (i % 2 == 0) // bar
                sb.Append($"<rect x=\"{x}\" y=\"0\" width=\"{w}\" height=\"{height}\" fill=\"#000000\"/>");
            x += w;
        }
        if (showCaption)
            sb.Append($"<text x=\"{width / 2}\" y=\"{height + 13}\" font-family=\"monospace\" " +
                      $"font-size=\"12\" text-anchor=\"middle\" fill=\"#000000\">" +
                      $"{WebUtility.HtmlEncode(payload)}</text>");
        sb.Append("</svg>");
        return sb.ToString();
    }

    // ── QR Code (byte mode, EC level M, versions 1-10) ─────────────────────
    private static readonly int[] EccPerBlockM = [0, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26];
    private static readonly int[] NumBlocksM = [0, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5];
    private static readonly int[] RemainderBits = [0, 0, 7, 7, 7, 7, 7, 0, 0, 0, 0];
    private static readonly int[][] AlignmentCenters =
    [
        [], [], [6, 18], [6, 22], [6, 26], [6, 30], [6, 34],
        [6, 22, 38], [6, 24, 42], [6, 26, 46], [6, 28, 50]
    ];

    public sealed record QrMatrix(int Version, int Mask, bool[,] Modules)
    {
        public int Size => Modules.GetLength(0);
    }

    private static int RawDataModules(int version)
    {
        int size = version * 4 + 17;
        int result = size * size;
        result -= 3 * 64; // finder patterns + separators
        result -= 2 * 15 + 1; // format info + dark module
        result -= (size - 16) * 2; // timing patterns
        int numAlign = AlignmentCenters[version].Length;
        if (numAlign > 0)
        {
            result -= (numAlign - 1) * (numAlign - 1) * 25;
            result -= (numAlign - 2) * 2 * 20;
            if (version >= 7) result -= 2 * 18; // version info
        }
        return result;
    }

    private static int DataCapacityCodewords(int version) =>
        RawDataModules(version) / 8 - EccPerBlockM[version] * NumBlocksM[version];

    /// <summary>Encode UTF-8 payload; smallest version 1-10 that fits at EC-M.</summary>
    public static QrMatrix EncodeQr(string payload)
    {
        byte[] data = Encoding.UTF8.GetBytes(payload ?? string.Empty);
        if (data.Length == 0)
            throw new ArgumentException("QR payload must not be empty.", nameof(payload));
        int version = 0;
        for (int v = 1; v <= 10; v++)
        {
            int countBits = v <= 9 ? 8 : 16;
            if (4 + countBits + data.Length * 8 <= DataCapacityCodewords(v) * 8)
            {
                version = v;
                break;
            }
        }
        if (version == 0)
            throw new ArgumentException(
                "QR payload is too long for version 10-M (max 213 bytes).", nameof(payload));

        byte[] dataCodewords = BuildDataCodewords(data, version);
        byte[] allCodewords = AddEccAndInterleave(dataCodewords, version);

        // Try every mask, keep the lowest-penalty symbol (spec rule).
        QrMatrix? best = null;
        int bestPenalty = int.MaxValue;
        for (int mask = 0; mask < 8; mask++)
        {
            bool[,] modules = DrawSymbol(version, allCodewords, mask);
            int penalty = Penalty(modules);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                best = new QrMatrix(version, mask, modules);
            }
        }
        return best!;
    }

    private static byte[] BuildDataCodewords(byte[] data, int version)
    {
        int capacityBits = DataCapacityCodewords(version) * 8;
        var bits = new List<bool>(capacityBits);
        void Append(int value, int length)
        {
            for (int i = length - 1; i >= 0; i--) bits.Add(((value >>> i) & 1) != 0);
        }
        Append(0b0100, 4); // byte mode
        Append(data.Length, version <= 9 ? 8 : 16);
        foreach (byte b in data) Append(b, 8);
        Append(0, Math.Min(4, capacityBits - bits.Count)); // terminator
        while (bits.Count % 8 != 0) bits.Add(false);
        for (int pad = 0xEC; bits.Count < capacityBits; pad ^= 0xEC ^ 0x11)
            Append(pad, 8);
        var result = new byte[bits.Count / 8];
        for (int i = 0; i < bits.Count; i++)
            if (bits[i]) result[i / 8] |= (byte)(1 << (7 - i % 8));
        return result;
    }

    private static byte[] AddEccAndInterleave(byte[] data, int version)
    {
        int numBlocks = NumBlocksM[version];
        int eccPerBlock = EccPerBlockM[version];
        int totalCodewords = RawDataModules(version) / 8;
        int shortBlockLen = totalCodewords / numBlocks;
        int longBlocks = totalCodewords % numBlocks;
        byte[] divisor = ReedSolomonDivisor(eccPerBlock);
        var blocks = new List<byte[]>();
        int offset = 0;
        for (int i = 0; i < numBlocks; i++)
        {
            int dataLen = shortBlockLen - eccPerBlock + (i >= numBlocks - longBlocks ? 1 : 0);
            byte[] block = data[offset..(offset + dataLen)];
            offset += dataLen;
            byte[] ecc = ReedSolomonRemainder(block, divisor);
            // Short blocks get a dummy pad byte between data and ECC so the
            // interleave below lines ECC up across blocks; it is skipped there.
            blocks.Add(dataLen == shortBlockLen - eccPerBlock
                ? [.. block, 0, .. ecc]
                : [.. block, .. ecc]);
        }
        var result = new List<byte>(totalCodewords);
        int numShortBlocks = numBlocks - longBlocks;
        for (int i = 0; i < blocks.Max(b => b.Length); i++)
            for (int j = 0; j < blocks.Count; j++)
                // Skip the dummy pad byte in short blocks (spec interleave).
                if (i != shortBlockLen - eccPerBlock || j >= numShortBlocks)
                    if (i < blocks[j].Length) result.Add(blocks[j][i]);
        return [.. result];
    }

    // GF(256) with primitive polynomial x^8+x^4+x^3+x^2+1 (0x11D), generator 2.
    private static byte GfMultiply(byte x, byte y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >>> 7) * 0x11D);
            if (((y >>> i) & 1) != 0) z ^= x;
        }
        return (byte)z;
    }

    private static byte[] ReedSolomonDivisor(int degree)
    {
        byte[] result = new byte[degree];
        result[^1] = 1;
        byte root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < result.Length; j++)
            {
                result[j] = GfMultiply(result[j], root);
                if (j + 1 < result.Length) result[j] ^= result[j + 1];
            }
            root = GfMultiply(root, 2);
        }
        return result;
    }

    private static byte[] ReedSolomonRemainder(byte[] data, byte[] divisor)
    {
        byte[] result = new byte[divisor.Length];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ result[0]);
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (int i = 0; i < result.Length; i++)
                result[i] ^= GfMultiply(divisor[i], factor);
        }
        return result;
    }

    private static bool[,] DrawSymbol(int version, byte[] codewords, int mask)
    {
        int size = version * 4 + 17;
        var modules = new bool[size, size];
        var function = new bool[size, size];

        void Set(int x, int y, bool dark)
        {
            if (x < 0 || x >= size || y < 0 || y >= size) return;
            modules[y, x] = dark;
            function[y, x] = true;
        }

        // Timing patterns.
        for (int i = 0; i < size; i++)
        {
            Set(6, i, i % 2 == 0);
            Set(i, 6, i % 2 == 0);
        }
        // Finder patterns with separators.
        foreach ((int cx, int cy) in new[] { (3, 3), (size - 4, 3), (3, size - 4) })
            for (int dy = -4; dy <= 4; dy++)
                for (int dx = -4; dx <= 4; dx++)
                {
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    Set(cx + dx, cy + dy, dist != 2 && dist != 4);
                }
        // Alignment patterns.
        int[] centers = AlignmentCenters[version];
        foreach (int cy in centers)
            foreach (int cx in centers)
            {
                if ((cx == centers[0] && cy == centers[0]) ||
                    (cx == centers[0] && cy == centers[^1]) ||
                    (cx == centers[^1] && cy == centers[0])) continue;
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                        Set(cx + dx, cy + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            }
        // Reserve format info areas (values drawn after mask choice) + dark module.
        DrawFormatBits(modules, function, size, mask);
        if (version >= 7)
        {
            int rem = version;
            for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >>> 11) * 0x1F25);
            int bits = version << 12 | rem;
            for (int i = 0; i < 18; i++)
            {
                bool dark = ((bits >>> i) & 1) != 0;
                Set(size - 11 + i % 3, i / 3, dark);
                Set(i / 3, size - 11 + i % 3, dark);
            }
        }

        // Data placement: zigzag from bottom-right in 2-column bands.
        int totalBits = codewords.Length * 8 + RemainderBits[version];
        int bitIndex = 0;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
            {
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    bool upward = ((right + 1) & 2) == 0;
                    int y = upward ? size - 1 - vert : vert;
                    if (function[y, x]) continue;
                    bool dark = false;
                    if (bitIndex < codewords.Length * 8)
                        dark = ((codewords[bitIndex / 8] >>> (7 - bitIndex % 8)) & 1) != 0;
                    if (bitIndex < totalBits && MaskApplies(mask, x, y)) dark = !dark;
                    modules[y, x] = dark;
                    bitIndex++;
                }
            }
        }
        return modules;
    }

    private static void DrawFormatBits(bool[,] modules, bool[,] function, int size, int mask)
    {
        int data = 0 << 3 | mask; // EC level M format bits = 00
        int rem = data;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >>> 9) * 0x537);
        int bits = (data << 10 | rem) ^ 0x5412;
        void Set(int x, int y, bool dark)
        {
            modules[y, x] = dark;
            function[y, x] = true;
        }
        for (int i = 0; i <= 5; i++) Set(8, i, ((bits >>> i) & 1) != 0);
        Set(8, 7, ((bits >>> 6) & 1) != 0);
        Set(8, 8, ((bits >>> 7) & 1) != 0);
        Set(7, 8, ((bits >>> 8) & 1) != 0);
        for (int i = 9; i < 15; i++) Set(14 - i, 8, ((bits >>> i) & 1) != 0);
        for (int i = 0; i < 8; i++) Set(size - 1 - i, 8, ((bits >>> i) & 1) != 0);
        for (int i = 8; i < 15; i++) Set(8, size - 15 + i, ((bits >>> i) & 1) != 0);
        Set(8, size - 8, true); // dark module
    }

    private static bool MaskApplies(int mask, int x, int y) => mask switch
    {
        0 => (x + y) % 2 == 0,
        1 => y % 2 == 0,
        2 => x % 3 == 0,
        3 => (x + y) % 3 == 0,
        4 => (x / 3 + y / 2) % 2 == 0,
        5 => x * y % 2 + x * y % 3 == 0,
        6 => (x * y % 2 + x * y % 3) % 2 == 0,
        7 => ((x + y) % 2 + x * y % 3) % 2 == 0,
        _ => false
    };

    private static int Penalty(bool[,] m)
    {
        int size = m.GetLength(0);
        int penalty = 0;
        // Adjacent modules in row/column with same color, runs of >=5.
        for (int y = 0; y < size; y++)
        {
            int runColor = -1, runLen = 0;
            for (int x = 0; x < size; x++)
            {
                int c = m[y, x] ? 1 : 0;
                if (c == runColor) runLen++;
                else { runColor = c; runLen = 1; }
                if (runLen == 5) penalty += 3;
                else if (runLen > 5) penalty += 1;
            }
        }
        for (int x = 0; x < size; x++)
        {
            int runColor = -1, runLen = 0;
            for (int y = 0; y < size; y++)
            {
                int c = m[y, x] ? 1 : 0;
                if (c == runColor) runLen++;
                else { runColor = c; runLen = 1; }
                if (runLen == 5) penalty += 3;
                else if (runLen > 5) penalty += 1;
            }
        }
        // 2x2 blocks of same color.
        for (int y = 0; y < size - 1; y++)
            for (int x = 0; x < size - 1; x++)
                if (m[y, x] == m[y, x + 1] && m[y, x] == m[y + 1, x] && m[y, x] == m[y + 1, x + 1])
                    penalty += 3;
        // Finder-like patterns 1:1:3:1:1 with 4-module light surround.
        for (int y = 0; y < size; y++)
        {
            int bits = 0;
            for (int x = 0; x < size; x++)
            {
                bits = ((bits << 1) & 0x7FF) | (m[y, x] ? 1 : 0);
                if (x >= 10 && (bits == 0b10111010000 || bits == 0b00001011101)) penalty += 40;
            }
        }
        for (int x = 0; x < size; x++)
        {
            int bits = 0;
            for (int y = 0; y < size; y++)
            {
                bits = ((bits << 1) & 0x7FF) | (m[y, x] ? 1 : 0);
                if (y >= 10 && (bits == 0b10111010000 || bits == 0b00001011101)) penalty += 40;
            }
        }
        // Balance of dark modules.
        int dark = 0;
        foreach (bool b in m) if (b) dark++;
        double percent = dark * 100.0 / (size * size);
        int lower = (int)Math.Floor(percent / 5) * 5;
        int upper = lower + 5;
        penalty += Math.Min(Math.Abs(lower - 50), Math.Abs(upper - 50)) / 5 * 10;
        return penalty;
    }

    public static string QrSvg(string payload, int moduleSize = 4, bool showCaption = false)
    {
        QrMatrix qr = EncodeQr(payload);
        int quiet = 4;
        int px = (qr.Size + quiet * 2) * moduleSize;
        int captionHeight = showCaption ? 16 : 0;
        var sb = new StringBuilder();
        sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{px}\" " +
                  $"height=\"{px + captionHeight}\" viewBox=\"0 0 {px} {px + captionHeight}\" " +
                  $"role=\"img\" aria-label=\"QR: {WebUtility.HtmlEncode(payload)}\">");
        sb.Append($"<rect x=\"0\" y=\"0\" width=\"{px}\" height=\"{px + captionHeight}\" fill=\"#ffffff\"/>");
        for (int y = 0; y < qr.Size; y++)
        {
            int x = 0;
            while (x < qr.Size)
            {
                if (!qr.Modules[y, x]) { x++; continue; }
                int start = x;
                while (x < qr.Size && qr.Modules[y, x]) x++;
                sb.Append($"<rect x=\"{(start + quiet) * moduleSize}\" y=\"{(y + quiet) * moduleSize}\" " +
                          $"width=\"{(x - start) * moduleSize}\" height=\"{moduleSize}\" fill=\"#000000\"/>");
            }
        }
        if (showCaption)
            sb.Append($"<text x=\"{px / 2}\" y=\"{px + 13}\" font-family=\"monospace\" font-size=\"11\" " +
                      $"text-anchor=\"middle\" fill=\"#000000\">{WebUtility.HtmlEncode(payload)}</text>");
        sb.Append("</svg>");
        return sb.ToString();
    }
}
