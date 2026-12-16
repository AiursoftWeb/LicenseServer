using System.Globalization;
using System.Text;

namespace Aiursoft.LicenseServer.Services.Licensing;

/// <summary>
/// Pure-C# vector graphics helpers for printable License Certificates of Authenticity:
/// ISO/IEC 15417 Code 128B barcodes and ISO/IEC 18004 QR Codes (Byte mode, ECC Level M).
/// </summary>
public static class CertificateGraphicsService
{
    // Standard Code 128 bar/space module widths for symbol values 0..106.
    // Values 0..105 have 6 elements (11 modules total); Stop (106) has 7 elements (13 modules total).
    private static readonly string[] Code128Patterns =
    [
        "212222", "222122", "222221", "121223", "121322", "131222", "122213", "122312",
        "132212", "221213", "221312", "231212", "112232", "122132", "122231", "113222",
        "123122", "123221", "223211", "221132", "221231", "213212", "223112", "312131",
        "311222", "321122", "321221", "312212", "322112", "322211", "212123", "212321",
        "232121", "111323", "131123", "131321", "112313", "132113", "132311", "211313",
        "231113", "231311", "112133", "112331", "132131", "113123", "113321", "133121",
        "313121", "211331", "231131", "213113", "213311", "213131", "311123", "311321",
        "331121", "312113", "312311", "332111", "314111", "221411", "431111", "111224",
        "111422", "121124", "121421", "141122", "141221", "112214", "112412", "122114",
        "122411", "142112", "142211", "241211", "221114", "413111", "241112", "134111",
        "111242", "121142", "121241", "114212", "124112", "124211", "411212", "421112",
        "421211", "212141", "214121", "412121", "111143", "111341", "131141", "114113",
        "114311", "411113", "411311", "113141", "114131", "311141", "411131", "211412",
        "211214", "211232", "2331112"
    ];

    /// <summary>
    /// Encodes printable ASCII text (codes 32..126) into an ISO/IEC 15417 Code 128B vector SVG string.
    /// </summary>
    public static string GenerateCode128BSvg(string text, int barHeight = 44, int quietZoneModules = 10, string cssClass = "coa-barcode-svg")
    {
        if (string.IsNullOrEmpty(text))
        {
            text = "AOS2";
        }

        const int startB = 104;
        const int stopCode = 106;

        var codes = new List<int>(text.Length + 3) { startB };
        var checksum = startB;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            var value = ch is >= ' ' and <= '~' ? ch - 32 : '?' - 32;
            codes.Add(value);
            checksum += value * (i + 1);
        }

        codes.Add(checksum % 103);
        codes.Add(stopCode);

        var path = new StringBuilder();
        var x = quietZoneModules;
        foreach (var code in codes)
        {
            var pattern = Code128Patterns[code];
            for (var i = 0; i < pattern.Length; i++)
            {
                var width = pattern[i] - '0';
                if ((i & 1) == 0)
                {
                    path.Append('M').Append(x).Append(" 0h").Append(width)
                        .Append('v').Append(barHeight).Append("h-").Append(width).Append('Z');
                }
                x += width;
            }
        }

        var totalWidth = x + quietZoneModules;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {totalWidth} {barHeight}\" preserveAspectRatio=\"none\" class=\"{cssClass}\" role=\"img\" aria-label=\"Code 128 Barcode\"><path fill=\"currentColor\" d=\"{path}\"/></svg>");
    }

    // QR Code Version 1..6 parameters for ECC Level M (single block for V1..V2, 2 blocks for V3..V6 where noted).
    // (Version, TotalCodewords, EcCodewordsPerBlock, NumBlocks, AlignmentCenters)
    private sealed record QrVersionSpec(int Version, int TotalCodewords, int EcPerBlock, int NumBlocks, int[] Alignment);

    private static readonly QrVersionSpec[] QrSpecsM =
    [
        new(1, 26, 10, 1, []),
        new(2, 44, 16, 1, [6, 18]),
        new(3, 70, 26, 1, [6, 22]),
        new(4, 100, 18, 2, [6, 26]),
        new(5, 134, 24, 2, [6, 30]),
        new(6, 172, 16, 4, [6, 34])
    ];

    /// <summary>
    /// Generates a standards-compliant ISO/IEC 18004 QR Code (Byte mode, ECC Level M) SVG string for URLs up to 106 UTF-8 bytes.
    /// </summary>
    public static string GenerateQrCodeSvg(string content, int quietZone = 2, string cssClass = "coa-qr-svg")
    {
        var payload = Encoding.UTF8.GetBytes(content);
        QrVersionSpec? spec = null;
        foreach (var candidate in QrSpecsM)
        {
            var dataCapacity = candidate.TotalCodewords - candidate.EcPerBlock * candidate.NumBlocks;
            // Byte mode overhead: 4 bits mode + 8 bits length + payload bytes + up to 4 bits terminator
            if (payload.Length + 2 <= dataCapacity)
            {
                spec = candidate;
                break;
            }
        }

        if (spec == null)
        {
            throw new ArgumentException("QR code payload exceeds supported Version 6 capacity.", nameof(content));
        }

        var dataCodewordsCount = spec.TotalCodewords - spec.EcPerBlock * spec.NumBlocks;
        var bits = new List<int>(dataCodewordsCount * 8);
        AppendBits(bits, 0b0100, 4); // Byte mode
        AppendBits(bits, payload.Length, 8);
        foreach (var b in payload)
        {
            AppendBits(bits, b, 8);
        }

        var maxBits = dataCodewordsCount * 8;
        var terminatorLen = Math.Min(4, maxBits - bits.Count);
        AppendBits(bits, 0, terminatorLen);
        while (bits.Count % 8 != 0)
        {
            bits.Add(0);
        }

        var dataCodewords = new List<byte>(dataCodewordsCount);
        for (var i = 0; i < bits.Count; i += 8)
        {
            byte val = 0;
            for (var j = 0; j < 8; j++)
            {
                val = (byte)((val << 1) | bits[i + j]);
            }
            dataCodewords.Add(val);
        }

        byte[] padBytes = [0xEC, 0x11];
        var padIdx = 0;
        while (dataCodewords.Count < dataCodewordsCount)
        {
            dataCodewords.Add(padBytes[padIdx]);
            padIdx ^= 1;
        }

        // Split into blocks & compute Reed-Solomon ECC
        var blockSize = dataCodewordsCount / spec.NumBlocks;
        var dataBlocks = new List<byte[]>(spec.NumBlocks);
        var eccBlocks = new List<byte[]>(spec.NumBlocks);
        var generator = ComputeRsGenerator(spec.EcPerBlock);
        for (var b = 0; b < spec.NumBlocks; b++)
        {
            var block = dataCodewords.Skip(b * blockSize).Take(blockSize).ToArray();
            dataBlocks.Add(block);
            eccBlocks.Add(ComputeRsRemainder(block, generator));
        }

        // Interleave codewords
        var allCodewords = new List<byte>(spec.TotalCodewords);
        for (var i = 0; i < blockSize; i++)
        {
            for (var b = 0; b < spec.NumBlocks; b++)
            {
                allCodewords.Add(dataBlocks[b][i]);
            }
        }
        for (var i = 0; i < spec.EcPerBlock; i++)
        {
            for (var b = 0; b < spec.NumBlocks; b++)
            {
                allCodewords.Add(eccBlocks[b][i]);
            }
        }

        var size = spec.Version * 4 + 17;
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];

        DrawFunctionPatterns(modules, isFunction, spec);
        DrawCodewords(modules, isFunction, allCodewords);

        // Pick best mask (0..7) by ISO/IEC 18004 penalty score
        var bestMask = 0;
        var bestPenalty = int.MaxValue;
        for (var mask = 0; mask < 8; mask++)
        {
            ApplyMask(modules, isFunction, mask);
            DrawFormatBits(modules, isFunction, mask);
            var penalty = ComputePenaltyScore(modules);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
            }
            ApplyMask(modules, isFunction, mask); // undo
        }

        ApplyMask(modules, isFunction, bestMask);
        DrawFormatBits(modules, isFunction, bestMask);

        var path = new StringBuilder();
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                if (modules[y, x])
                {
                    path.Append('M').Append(x + quietZone).Append(' ').Append(y + quietZone)
                        .Append("h1v1h-1Z");
                }
            }
        }

        var viewSize = size + quietZone * 2;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {viewSize} {viewSize}\" shape-rendering=\"crispEdges\" class=\"{cssClass}\" role=\"img\" aria-label=\"Verification QR Code\"><rect width=\"{viewSize}\" height=\"{viewSize}\" fill=\"#ffffff\"/><path fill=\"currentColor\" d=\"{path}\"/></svg>");
    }

    private static void AppendBits(List<int> bits, int value, int length)
    {
        for (var i = length - 1; i >= 0; i--)
        {
            bits.Add((value >> i) & 1);
        }
    }

    private static byte GfMultiply(byte x, byte y)
    {
        var z = 0;
        for (var i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    private static byte[] ComputeRsGenerator(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        byte root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < degree; j++)
            {
                result[j] = GfMultiply(result[j], root);
                if (j + 1 < degree)
                {
                    result[j] ^= result[j + 1];
                }
            }
            root = GfMultiply(root, 0x02);
        }
        return result;
    }

    private static byte[] ComputeRsRemainder(byte[] data, byte[] generator)
    {
        var result = new byte[generator.Length];
        foreach (var b in data)
        {
            var factor = (byte)(b ^ result[0]);
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (var i = 0; i < generator.Length; i++)
            {
                result[i] ^= GfMultiply(generator[i], factor);
            }
        }
        return result;
    }

    private static void SetFunctionModule(bool[,] modules, bool[,] isFunction, int x, int y, bool isDark)
    {
        var size = modules.GetLength(0);
        if (x < 0 || y < 0 || x >= size || y >= size)
        {
            return;
        }
        modules[y, x] = isDark;
        isFunction[y, x] = true;
    }

    private static void DrawFinderPattern(bool[,] modules, bool[,] isFunction, int cx, int cy)
    {
        for (var dy = -4; dy <= 4; dy++)
        {
            for (var dx = -4; dx <= 4; dx++)
            {
                var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                var dark = dist != 2 && dist != 4;
                SetFunctionModule(modules, isFunction, cx + dx, cy + dy, dark);
            }
        }
    }

    private static void DrawAlignmentPattern(bool[,] modules, bool[,] isFunction, int cx, int cy)
    {
        for (var dy = -2; dy <= 2; dy++)
        {
            for (var dx = -2; dx <= 2; dx++)
            {
                var dark = Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1;
                SetFunctionModule(modules, isFunction, cx + dx, cy + dy, dark);
            }
        }
    }

    private static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunction, QrVersionSpec spec)
    {
        var size = modules.GetLength(0);

        // Timing patterns
        for (var i = 0; i < size; i++)
        {
            SetFunctionModule(modules, isFunction, 6, i, (i & 1) == 0);
            SetFunctionModule(modules, isFunction, i, 6, (i & 1) == 0);
        }

        // Finder patterns + separators
        DrawFinderPattern(modules, isFunction, 3, 3);
        DrawFinderPattern(modules, isFunction, size - 4, 3);
        DrawFinderPattern(modules, isFunction, 3, size - 4);

        // Alignment patterns
        foreach (var cy in spec.Alignment)
        {
            foreach (var cx in spec.Alignment)
            {
                var overlapsFinder =
                    (cx == 6 && cy == 6) ||
                    (cx == 6 && cy == size - 7) ||
                    (cx == size - 7 && cy == 6);
                if (!overlapsFinder)
                {
                    DrawAlignmentPattern(modules, isFunction, cx, cy);
                }
            }
        }

        // Reserve format info areas (filled after mask selection)
        DrawFormatBits(modules, isFunction, 0);
    }

    private static void DrawFormatBits(bool[,] modules, bool[,] isFunction, int mask)
    {
        // ECC Level M format indicator bits are 00, so the 5-bit format data equals the 3-bit mask index.
        var data = mask;
        var rem = data;
        for (var i = 0; i < 10; i++)
        {
            rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        }
        var bits = ((data << 10) | rem) ^ 0x5412;

        var size = modules.GetLength(0);

        // First copy (around top-left finder)
        for (var i = 0; i <= 5; i++)
        {
            SetFunctionModule(modules, isFunction, 8, i, ((bits >> i) & 1) != 0);
        }
        SetFunctionModule(modules, isFunction, 8, 7, ((bits >> 6) & 1) != 0);
        SetFunctionModule(modules, isFunction, 8, 8, ((bits >> 7) & 1) != 0);
        SetFunctionModule(modules, isFunction, 7, 8, ((bits >> 8) & 1) != 0);
        for (var i = 9; i < 15; i++)
        {
            SetFunctionModule(modules, isFunction, 14 - i, 8, ((bits >> i) & 1) != 0);
        }

        // Second copy (top-right and bottom-left)
        for (var i = 0; i < 8; i++)
        {
            SetFunctionModule(modules, isFunction, size - 1 - i, 8, ((bits >> i) & 1) != 0);
        }
        for (var i = 8; i < 15; i++)
        {
            SetFunctionModule(modules, isFunction, 8, size - 15 + i, ((bits >> i) & 1) != 0);
        }
        // Dark module
        SetFunctionModule(modules, isFunction, 8, size - 8, true);
    }

    private static void DrawCodewords(bool[,] modules, bool[,] isFunction, List<byte> codewords)
    {
        var size = modules.GetLength(0);
        var bitIdx = 0;
        var totalBits = codewords.Count * 8;

        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
            {
                right = 5;
            }
            for (var vert = 0; vert < size; vert++)
            {
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    var upward = ((right + 1) & 2) == 0;
                    var y = upward ? size - 1 - vert : vert;
                    if (!isFunction[y, x] && bitIdx < totalBits)
                    {
                        var dark = ((codewords[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        modules[y, x] = dark;
                        bitIdx++;
                    }
                }
            }
        }
    }

    private static void ApplyMask(bool[,] modules, bool[,] isFunction, int mask)
    {
        var size = modules.GetLength(0);
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                if (isFunction[y, x])
                {
                    continue;
                }
                var invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (x / 3 + y / 2) % 2 == 0,
                    5 => (x * y) % 2 + (x * y) % 3 == 0,
                    6 => ((x * y) % 2 + (x * y) % 3) % 2 == 0,
                    7 => ((x + y) % 2 + (x * y) % 3) % 2 == 0,
                    _ => false
                };
                if (invert)
                {
                    modules[y, x] = !modules[y, x];
                }
            }
        }
    }

    private static int ComputePenaltyScore(bool[,] modules)
    {
        var size = modules.GetLength(0);
        var penalty = 0;

        // Horizontal and vertical runs
        for (var y = 0; y < size; y++)
        {
            var runColor = false;
            var runLen = 0;
            for (var x = 0; x < size; x++)
            {
                if (modules[y, x] == runColor)
                {
                    runLen++;
                    if (runLen == 5) penalty += 3;
                    else if (runLen > 5) penalty += 1;
                }
                else
                {
                    runColor = modules[y, x];
                    runLen = 1;
                }
            }
        }

        for (var x = 0; x < size; x++)
        {
            var runColor = false;
            var runLen = 0;
            for (var y = 0; y < size; y++)
            {
                if (modules[y, x] == runColor)
                {
                    runLen++;
                    if (runLen == 5) penalty += 3;
                    else if (runLen > 5) penalty += 1;
                }
                else
                {
                    runColor = modules[y, x];
                    runLen = 1;
                }
            }
        }

        // 2x2 blocks
        for (var y = 0; y < size - 1; y++)
        {
            for (var x = 0; x < size - 1; x++)
            {
                var c = modules[y, x];
                if (c == modules[y, x + 1] && c == modules[y + 1, x] && c == modules[y + 1, x + 1])
                {
                    penalty += 3;
                }
            }
        }

        return penalty;
    }
}
