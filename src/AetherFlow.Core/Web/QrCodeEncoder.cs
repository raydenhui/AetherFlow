using System.Text;

namespace AetherFlow.Core.Web;

/// <summary>
/// Square QR symbol module matrix rendered from <see cref="QrCodeEncoder"/>.
/// </summary>
public sealed record QrMatrix(int Size, bool[] Modules)
{
    public bool Get(int x, int y)
    {
        if ((uint)x >= (uint)Size)
            throw new ArgumentOutOfRangeException(nameof(x));
        if ((uint)y >= (uint)Size)
            throw new ArgumentOutOfRangeException(nameof(y));

        return Modules[y * Size + x];
    }

    /// <summary>
    /// Renders the matrix as a self-contained SVG with merged horizontal path runs and no scripts.
    /// </summary>
    public string ToSvg(int quietZone = 4)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(quietZone);

        var dimension = Size + (quietZone * 2);
        var path = new StringBuilder();

        for (var y = 0; y < Size; y++)
        {
            var x = 0;
            while (x < Size)
            {
                if (!Modules[y * Size + x])
                {
                    x++;
                    continue;
                }

                var runStart = x;
                while (x < Size && Modules[y * Size + x])
                    x++;

                path.Append('M')
                    .Append(runStart + quietZone)
                    .Append(',')
                    .Append(y + quietZone)
                    .Append('h')
                    .Append(x - runStart)
                    .Append("v1h-")
                    .Append(x - runStart)
                    .Append('z');
            }
        }

        return $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {dimension} {dimension}\" role=\"img\" aria-label=\"Pairing QR code\"><rect width=\"{dimension}\" height=\"{dimension}\" fill=\"#ffffff\"/><path d=\"{path}\" fill=\"#000000\"/></svg>";
    }
}

/// <summary>
/// Pure C# ISO/IEC 18004 QR encoder supporting Byte mode, ECC Level M, and Versions 1–6 (up to 106 UTF-8 bytes).
/// </summary>
public static class QrCodeEncoder
{
    public const int MaxUtf8Bytes = 106;

    private const int EccFormatBitsM = 0b00;
    private const int FormatXorMask = 0x5412;
    private const int FormatBchGenerator = 0x537;

    internal sealed record VersionSpec(
        int Version,
        int Size,
        int DataCodewords,
        int EcCodewordsPerBlock,
        int BlockCount,
        int MaxPayloadBytes,
        int[] AlignmentCenters);

    // ISO/IEC 18004 Table 7 & Table 9 values for ECC Level M, Versions 1–6.
    internal static readonly VersionSpec[] Versions =
    [
        new(1, 21, 16, 10, 1, 14, []),
        new(2, 25, 28, 16, 1, 26, [6, 18]),
        new(3, 29, 44, 26, 1, 42, [6, 22]),
        new(4, 33, 64, 18, 2, 62, [6, 26]),
        new(5, 37, 86, 24, 2, 84, [6, 30]),
        new(6, 41, 108, 16, 4, 106, [6, 34])
    ];

    private static readonly byte[] GfExp = BuildGfExp();
    private static readonly byte[] GfLog = BuildGfLog(GfExp);

    public static QrMatrix Encode(string text)
    {
        if (string.IsNullOrEmpty(text))
            throw new ArgumentException("QR payload must not be null or empty.", nameof(text));

        var utf8 = Encoding.UTF8.GetBytes(text);
        if (utf8.Length > MaxUtf8Bytes)
            throw new ArgumentException($"QR payload exceeds the {MaxUtf8Bytes}-byte limit ({utf8.Length} bytes).", nameof(text));

        var spec = SelectVersion(utf8.Length);
        var dataCodewords = BuildDataCodewords(utf8, spec);
        var allCodewords = BuildInterleavedCodewords(dataCodewords, spec);

        var size = spec.Size;
        var baseModules = new bool[size * size];
        var isFunction = new bool[size * size];

        DrawFunctionPatterns(baseModules, isFunction, spec);
        PlaceCodewords(baseModules, isFunction, size, allCodewords);

        var bestMask = 0;
        var bestPenalty = int.MaxValue;
        bool[]? bestModules = null;

        for (var mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[])baseModules.Clone();
            ApplyMask(candidate, isFunction, size, mask);
            DrawFormatInfo(candidate, isFunction, size, mask);

            var penalty = ComputePenalty(candidate, size);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
                bestModules = candidate;
            }
        }

        _ = bestMask;
        return new QrMatrix(size, bestModules!);
    }

    internal static VersionSpec SelectVersion(int byteLength)
    {
        foreach (var spec in Versions)
        {
            if (byteLength <= spec.MaxPayloadBytes)
                return spec;
        }

        throw new ArgumentException($"QR payload exceeds the {MaxUtf8Bytes}-byte limit ({byteLength} bytes).", nameof(byteLength));
    }

    internal static byte[] BuildDataCodewords(ReadOnlySpan<byte> payload, VersionSpec spec)
    {
        var totalBits = spec.DataCodewords * 8;
        var bits = new List<bool>(totalBits);

        // Byte mode indicator (0100) followed by 8-bit character count (Versions 1–9).
        AppendBits(bits, 0b0100, 4);
        AppendBits(bits, payload.Length, 8);
        foreach (var b in payload)
            AppendBits(bits, b, 8);

        var terminatorBits = Math.Min(4, totalBits - bits.Count);
        for (var i = 0; i < terminatorBits; i++)
            bits.Add(false);

        while (bits.Count % 8 != 0)
            bits.Add(false);

        var result = new byte[spec.DataCodewords];
        var byteCount = bits.Count / 8;
        for (var i = 0; i < byteCount; i++)
        {
            byte value = 0;
            for (var bit = 0; bit < 8; bit++)
                value = (byte)((value << 1) | (bits[i * 8 + bit] ? 1 : 0));
            result[i] = value;
        }

        // Alternate ISO 18004 pad bytes 0xEC and 0x11 to fill remaining capacity.
        for (var i = byteCount; i < result.Length; i++)
            result[i] = ((i - byteCount) % 2 == 0) ? (byte)0xEC : (byte)0x11;

        return result;
    }

    internal static byte[] BuildInterleavedCodewords(ReadOnlySpan<byte> dataCodewords, VersionSpec spec)
    {
        var blockDataLen = spec.DataCodewords / spec.BlockCount;
        var dataBlocks = new byte[spec.BlockCount][];
        var ecBlocks = new byte[spec.BlockCount][];
        var generator = BuildGeneratorPolynomial(spec.EcCodewordsPerBlock);

        for (var b = 0; b < spec.BlockCount; b++)
        {
            var block = dataCodewords.Slice(b * blockDataLen, blockDataLen).ToArray();
            dataBlocks[b] = block;
            ecBlocks[b] = ComputeReedSolomon(block, generator, spec.EcCodewordsPerBlock);
        }

        var output = new byte[spec.DataCodewords + (spec.BlockCount * spec.EcCodewordsPerBlock)];
        var index = 0;

        for (var i = 0; i < blockDataLen; i++)
        {
            for (var b = 0; b < spec.BlockCount; b++)
                output[index++] = dataBlocks[b][i];
        }

        for (var i = 0; i < spec.EcCodewordsPerBlock; i++)
        {
            for (var b = 0; b < spec.BlockCount; b++)
                output[index++] = ecBlocks[b][i];
        }

        return output;
    }

    internal static int ComputeFormatBits(int mask)
    {
        var data = (EccFormatBitsM << 3) | (mask & 0b111);
        var rem = data;
        for (var i = 0; i < 10; i++)
            rem = (rem << 1) ^ (((rem >> 9) & 1) * FormatBchGenerator);

        return ((data << 10) | rem) ^ FormatXorMask;
    }

    internal static byte GfMul(byte a, byte b)
        => (a == 0 || b == 0) ? (byte)0 : GfExp[GfLog[a] + GfLog[b]];

    private static byte[] BuildGfExp()
    {
        var exp = new byte[512];
        var x = 1;
        for (var i = 0; i < 255; i++)
        {
            exp[i] = (byte)x;
            exp[i + 255] = (byte)x;
            x <<= 1;
            if (x >= 256)
                x ^= 0x11D;
        }

        return exp;
    }

    private static byte[] BuildGfLog(byte[] exp)
    {
        var log = new byte[256];
        for (var i = 0; i < 255; i++)
            log[exp[i]] = (byte)i;
        return log;
    }

    private static byte[] BuildGeneratorPolynomial(int ecLength)
    {
        var poly = new byte[] { 1 };
        for (var i = 0; i < ecLength; i++)
        {
            var root = GfExp[i];
            var next = new byte[poly.Length + 1];
            for (var j = 0; j < poly.Length; j++)
            {
                next[j] ^= poly[j];
                next[j + 1] ^= GfMul(poly[j], root);
            }

            poly = next;
        }

        return poly;
    }

    private static byte[] ComputeReedSolomon(byte[] data, byte[] generator, int ecLength)
    {
        var remainder = new byte[ecLength];
        foreach (var value in data)
        {
            var factor = (byte)(value ^ remainder[0]);
            Array.Copy(remainder, 1, remainder, 0, ecLength - 1);
            remainder[ecLength - 1] = 0;

            for (var i = 0; i < ecLength; i++)
                remainder[i] ^= GfMul(generator[i + 1], factor);
        }

        return remainder;
    }

    private static void AppendBits(List<bool> target, int value, int bitCount)
    {
        for (var i = bitCount - 1; i >= 0; i--)
            target.Add(((value >> i) & 1) != 0);
    }

    private static void DrawFunctionPatterns(bool[] modules, bool[] isFunction, VersionSpec spec)
    {
        var size = spec.Size;

        // Reserve timing patterns first, then overlay finders, alignment patterns, format strips, and the dark module.
        for (var i = 0; i < size; i++)
        {
            var dark = i % 2 == 0;
            SetFunctionModule(modules, isFunction, size, i, 6, dark);
            SetFunctionModule(modules, isFunction, size, 6, i, dark);
        }

        DrawFinderPattern(modules, isFunction, size, 3, 3);
        DrawFinderPattern(modules, isFunction, size, size - 4, 3);
        DrawFinderPattern(modules, isFunction, size, 3, size - 4);

        var centers = spec.AlignmentCenters;
        for (var i = 0; i < centers.Length; i++)
        {
            for (var j = 0; j < centers.Length; j++)
            {
                var cx = centers[i];
                var cy = centers[j];
                if ((i == 0 && j == 0) ||
                    (i == 0 && j == centers.Length - 1) ||
                    (i == centers.Length - 1 && j == 0))
                {
                    continue;
                }

                DrawAlignmentPattern(modules, isFunction, size, cx, cy);
            }
        }

        // Reserve format info cells before codeword placement.
        DrawFormatInfo(modules, isFunction, size, mask: 0);
        SetFunctionModule(modules, isFunction, size, 8, size - 8, true);
    }

    private static void DrawFinderPattern(bool[] modules, bool[] isFunction, int size, int cx, int cy)
    {
        for (var dy = -4; dy <= 4; dy++)
        {
            for (var dx = -4; dx <= 4; dx++)
            {
                var x = cx + dx;
                var y = cy + dy;
                if ((uint)x >= (uint)size || (uint)y >= (uint)size)
                    continue;

                var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                var dark = dist != 2 && dist != 4;
                SetFunctionModule(modules, isFunction, size, x, y, dark);
            }
        }
    }

    private static void DrawAlignmentPattern(bool[] modules, bool[] isFunction, int size, int cx, int cy)
    {
        for (var dy = -2; dy <= 2; dy++)
        {
            for (var dx = -2; dx <= 2; dx++)
            {
                var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                SetFunctionModule(modules, isFunction, size, cx + dx, cy + dy, dist != 1);
            }
        }
    }

    private static void DrawFormatInfo(bool[] modules, bool[] isFunction, int size, int mask)
    {
        var bits = ComputeFormatBits(mask);

        for (var i = 0; i <= 5; i++)
            SetFunctionModule(modules, isFunction, size, 8, i, ((bits >> i) & 1) != 0);
        SetFunctionModule(modules, isFunction, size, 8, 7, ((bits >> 6) & 1) != 0);
        SetFunctionModule(modules, isFunction, size, 8, 8, ((bits >> 7) & 1) != 0);
        SetFunctionModule(modules, isFunction, size, 7, 8, ((bits >> 8) & 1) != 0);
        for (var i = 9; i < 15; i++)
            SetFunctionModule(modules, isFunction, size, 14 - i, 8, ((bits >> i) & 1) != 0);

        for (var i = 0; i < 8; i++)
            SetFunctionModule(modules, isFunction, size, size - 1 - i, 8, ((bits >> i) & 1) != 0);
        for (var i = 8; i < 15; i++)
            SetFunctionModule(modules, isFunction, size, 8, size - 15 + i, ((bits >> i) & 1) != 0);

        SetFunctionModule(modules, isFunction, size, 8, size - 8, true);
    }

    private static void SetFunctionModule(bool[] modules, bool[] isFunction, int size, int x, int y, bool dark)
    {
        var idx = y * size + x;
        modules[idx] = dark;
        isFunction[idx] = true;
    }

    private static void PlaceCodewords(bool[] modules, bool[] isFunction, int size, ReadOnlySpan<byte> codewords)
    {
        var totalBits = codewords.Length * 8;
        var bitIndex = 0;
        var upward = true;

        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
                right--;

            for (var step = 0; step < size; step++)
            {
                var y = upward ? size - 1 - step : step;
                for (var colOffset = 0; colOffset < 2; colOffset++)
                {
                    var x = right - colOffset;
                    var idx = y * size + x;
                    if (isFunction[idx])
                        continue;

                    if (bitIndex < totalBits)
                    {
                        var cw = codewords[bitIndex >> 3];
                        modules[idx] = ((cw >> (7 - (bitIndex & 7))) & 1) != 0;
                        bitIndex++;
                    }
                    else
                    {
                        modules[idx] = false;
                    }
                }
            }

            upward = !upward;
        }
    }

    private static void ApplyMask(bool[] modules, bool[] isFunction, int size, int mask)
    {
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var idx = y * size + x;
                if (isFunction[idx])
                    continue;

                var invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => ((y / 2) + (x / 3)) % 2 == 0,
                    5 => ((x * y) % 2) + ((x * y) % 3) == 0,
                    6 => (((x * y) % 2) + ((x * y) % 3)) % 2 == 0,
                    7 => (((x + y) % 2) + ((x * y) % 3)) % 2 == 0,
                    _ => false
                };

                if (invert)
                    modules[idx] = !modules[idx];
            }
        }
    }

    private static int ComputePenalty(bool[] modules, int size)
    {
        var penalty = 0;

        // Rule 1: runs of 5+ same-colored modules in rows and columns.
        for (var y = 0; y < size; y++)
            penalty += ScoreLineRuns(modules, y * size, 1, size);
        for (var x = 0; x < size; x++)
            penalty += ScoreLineRuns(modules, x, size, size);

        // Rule 2: 2x2 blocks of the same color.
        for (var y = 0; y < size - 1; y++)
        {
            for (var x = 0; x < size - 1; x++)
            {
                var color = modules[y * size + x];
                if (color == modules[y * size + x + 1] &&
                    color == modules[(y + 1) * size + x] &&
                    color == modules[(y + 1) * size + x + 1])
                {
                    penalty += 3;
                }
            }
        }

        // Rule 3: finder-like 1:1:3:1:1 patterns bordered by 4 light modules.
        for (var y = 0; y < size; y++)
            penalty += ScoreFinderPatterns(modules, y * size, 1, size);
        for (var x = 0; x < size; x++)
            penalty += ScoreFinderPatterns(modules, x, size, size);

        // Rule 4: dark module balance deviation from 50%.
        var darkCount = 0;
        for (var i = 0; i < modules.Length; i++)
        {
            if (modules[i])
                darkCount++;
        }

        var total = modules.Length;
        var steps = Math.Abs((darkCount * 20) - (total * 10)) / total;
        penalty += steps * 10;

        return penalty;
    }

    private static int ScoreLineRuns(bool[] modules, int start, int stride, int length)
    {
        var penalty = 0;
        var runColor = modules[start];
        var runLength = 1;

        for (var i = 1; i < length; i++)
        {
            var color = modules[start + (i * stride)];
            if (color == runColor)
            {
                runLength++;
            }
            else
            {
                if (runLength >= 5)
                    penalty += runLength - 2;
                runColor = color;
                runLength = 1;
            }
        }

        if (runLength >= 5)
            penalty += runLength - 2;

        return penalty;
    }

    private static int ScoreFinderPatterns(bool[] modules, int start, int stride, int length)
    {
        var penalty = 0;
        for (var i = 0; i <= length - 11; i++)
        {
            var matchForward =
                modules[start + (i * stride)] &&
                !modules[start + ((i + 1) * stride)] &&
                modules[start + ((i + 2) * stride)] &&
                modules[start + ((i + 3) * stride)] &&
                modules[start + ((i + 4) * stride)] &&
                !modules[start + ((i + 5) * stride)] &&
                modules[start + ((i + 6) * stride)] &&
                !modules[start + ((i + 7) * stride)] &&
                !modules[start + ((i + 8) * stride)] &&
                !modules[start + ((i + 9) * stride)] &&
                !modules[start + ((i + 10) * stride)];

            var matchBackward =
                !modules[start + (i * stride)] &&
                !modules[start + ((i + 1) * stride)] &&
                !modules[start + ((i + 2) * stride)] &&
                !modules[start + ((i + 3) * stride)] &&
                modules[start + ((i + 4) * stride)] &&
                !modules[start + ((i + 5) * stride)] &&
                modules[start + ((i + 6) * stride)] &&
                modules[start + ((i + 7) * stride)] &&
                modules[start + ((i + 8) * stride)] &&
                !modules[start + ((i + 9) * stride)] &&
                modules[start + ((i + 10) * stride)];

            if (matchForward || matchBackward)
                penalty += 40;
        }

        return penalty;
    }
}
