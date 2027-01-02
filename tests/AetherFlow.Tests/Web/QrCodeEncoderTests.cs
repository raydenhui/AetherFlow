using System.Text;
using AetherFlow.Core.Web;

namespace AetherFlow.Tests;

public sealed class QrCodeEncoderTests
{
    [Theory]
    [InlineData(1, 1, 21)]
    [InlineData(14, 1, 21)]
    [InlineData(15, 2, 25)]
    [InlineData(26, 2, 25)]
    [InlineData(27, 3, 29)]
    [InlineData(42, 3, 29)]
    [InlineData(43, 4, 33)]
    [InlineData(62, 4, 33)]
    [InlineData(63, 5, 37)]
    [InlineData(84, 5, 37)]
    [InlineData(85, 6, 41)]
    [InlineData(106, 6, 41)]
    public void Encode_SelectsExpectedVersionAndSizeAtPayloadBoundaries(int length, int expectedVersion, int expectedSize)
    {
        var payload = new string('a', length);
        var spec = QrCodeEncoder.SelectVersion(length);
        var matrix = QrCodeEncoder.Encode(payload);

        Assert.Equal(expectedVersion, spec.Version);
        Assert.Equal(expectedSize, matrix.Size);
        Assert.Equal(expectedSize * expectedSize, matrix.Modules.Length);
    }

    [Fact]
    public void Encode_CountsUtf8BytesForVersionSelectionAndLimit()
    {
        // Each CJK character encodes to 3 UTF-8 bytes.
        var fiveCjk = "日本語テスト"[..5]; // 15 UTF-8 bytes -> Version 2 (size 25)
        Assert.Equal(15, Encoding.UTF8.GetByteCount(fiveCjk));
        Assert.Equal(25, QrCodeEncoder.Encode(fiveCjk).Size);

        var tooLong = new string('あ', 36); // 108 UTF-8 bytes > 106
        Assert.Throws<ArgumentException>(() => QrCodeEncoder.Encode(tooLong));
    }

    [Fact]
    public void Encode_RejectsNullEmptyAndOversizedPayloads()
    {
        Assert.Throws<ArgumentException>(() => QrCodeEncoder.Encode(null!));
        Assert.Throws<ArgumentException>(() => QrCodeEncoder.Encode(string.Empty));
        Assert.Throws<ArgumentException>(() => QrCodeEncoder.Encode(new string('x', QrCodeEncoder.MaxUtf8Bytes + 1)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void Encode_DrawsValidFindersSeparatorsTimingDarkModuleAlignmentAndFormatInfo(int version)
    {
        var spec = QrCodeEncoder.Versions[version - 1];
        var payload = $"http://192.168.1.42:38413/remote?p={new string('Z', spec.MaxPayloadBytes)}".Substring(0, spec.MaxPayloadBytes);
        var matrix = QrCodeEncoder.Encode(payload);
        var size = matrix.Size;

        AssertFinderAndSeparator(matrix, 3, 3);
        AssertFinderAndSeparator(matrix, size - 4, 3);
        AssertFinderAndSeparator(matrix, 3, size - 4);

        for (var i = 8; i < size - 8; i++)
        {
            Assert.Equal(i % 2 == 0, matrix.Get(i, 6));
            Assert.Equal(i % 2 == 0, matrix.Get(6, i));
        }

        Assert.True(matrix.Get(8, size - 8));

        if (version >= 2)
        {
            var center = size - 7;
            for (var dy = -2; dy <= 2; dy++)
            {
                for (var dx = -2; dx <= 2; dx++)
                {
                    var expectedDark = Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1;
                    Assert.Equal(expectedDark, matrix.Get(center + dx, center + dy));
                }
            }
        }

        var copy1 = ReadFormatBitsCopy1(matrix);
        var copy2 = ReadFormatBitsCopy2(matrix);
        Assert.Equal(copy1, copy2);

        var matchingMasks = Enumerable.Range(0, 8)
            .Where(mask => QrCodeEncoder.ComputeFormatBits(mask) == copy1)
            .ToList();
        Assert.Single(matchingMasks);
    }

    [Fact]
    public void BuildInterleavedCodewords_InterleavesMultiBlockVersionsWithValidSyndromes()
    {
        foreach (var version in new[] { 4, 5, 6 })
        {
            var spec = QrCodeEncoder.Versions[version - 1];
            var payload = Encoding.UTF8.GetBytes(new string((char)('A' + version), spec.MaxPayloadBytes));
            var data = QrCodeEncoder.BuildDataCodewords(payload, spec);
            var interleaved = QrCodeEncoder.BuildInterleavedCodewords(data, spec);

            var blockDataLen = spec.DataCodewords / spec.BlockCount;
            Assert.Equal(spec.DataCodewords + (spec.BlockCount * spec.EcCodewordsPerBlock), interleaved.Length);

            // Verify exact column-major interleaving across blocks.
            for (var i = 0; i < blockDataLen; i++)
            {
                for (var b = 0; b < spec.BlockCount; b++)
                {
                    Assert.Equal(data[b * blockDataLen + i], interleaved[i * spec.BlockCount + b]);
                }
            }

            // De-interleave each block and verify every Reed-Solomon syndrome equals 0.
            var ecStart = spec.DataCodewords;
            for (var b = 0; b < spec.BlockCount; b++)
            {
                var codeword = new byte[blockDataLen + spec.EcCodewordsPerBlock];
                for (var i = 0; i < blockDataLen; i++)
                    codeword[i] = interleaved[i * spec.BlockCount + b];
                for (var i = 0; i < spec.EcCodewordsPerBlock; i++)
                    codeword[blockDataLen + i] = interleaved[ecStart + (i * spec.BlockCount) + b];

                AssertZeroSyndromes(codeword, spec.EcCodewordsPerBlock);
            }
        }
    }

    [Fact]
    public void Encode_RoundTripsDecodedPayloadAcrossVersions1Through6()
    {
        var payloads = new[]
        {
            "af://v1",
            "http://10.0.0.5:38413/ok",
            "http://192.168.1.42:38413/remote?pair=AbC",
            "http://192.168.1.42:38413/remote?pair=AbCdEfGhIjKlMnOpQrStUv",
            "https://example.invalid/remote?pair=" + new string('9', 45),
            "http://192.168.100.200:38413/remote?pair=" + new string('k', 65)
        };

        for (var i = 0; i < payloads.Length; i++)
        {
            var expectedVersion = i + 1;
            var matrix = QrCodeEncoder.Encode(payloads[i]);
            var spec = QrCodeEncoder.Versions[expectedVersion - 1];
            Assert.Equal(spec.Size, matrix.Size);

            var decoded = DecodeByteModePayload(matrix, spec);
            Assert.Equal(payloads[i], decoded);
        }
    }

    [Fact]
    public void ToSvg_IsDeterministicHasAccessibleMarkupAndNoScripts()
    {
        var matrix = QrCodeEncoder.Encode("http://192.168.1.42:38413/remote?pair=AbCdEfGhIjKlMnOpQrStUv");
        var svg1 = matrix.ToSvg();
        var svg2 = matrix.ToSvg();
        var expectedDim = matrix.Size + 8;

        Assert.Equal(svg1, svg2);
        Assert.StartsWith("<svg xmlns=\"http://www.w3.org/2000/svg\"", svg1, StringComparison.Ordinal);
        Assert.Contains($"viewBox=\"0 0 {expectedDim} {expectedDim}\"", svg1, StringComparison.Ordinal);
        Assert.Contains("role=\"img\"", svg1, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Pairing QR code\"", svg1, StringComparison.Ordinal);
        Assert.Contains("fill=\"#ffffff\"", svg1, StringComparison.Ordinal);
        Assert.Contains("fill=\"#000000\"", svg1, StringComparison.Ordinal);
        Assert.EndsWith("</svg>", svg1, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", svg1, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<ArgumentOutOfRangeException>(() => matrix.ToSvg(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => matrix.Get(-1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => matrix.Get(0, matrix.Size));
    }

    private static void AssertFinderAndSeparator(QrMatrix matrix, int cx, int cy)
    {
        for (var dy = -4; dy <= 4; dy++)
        {
            for (var dx = -4; dx <= 4; dx++)
            {
                var x = cx + dx;
                var y = cy + dy;
                if (x < 0 || y < 0 || x >= matrix.Size || y >= matrix.Size)
                    continue;

                var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                var expectedDark = dist != 2 && dist != 4;
                Assert.Equal(expectedDark, matrix.Get(x, y));
            }
        }
    }

    private static int ReadFormatBitsCopy1(QrMatrix matrix)
    {
        var bits = 0;
        for (var i = 0; i <= 5; i++)
            bits |= (matrix.Get(8, i) ? 1 : 0) << i;
        bits |= (matrix.Get(8, 7) ? 1 : 0) << 6;
        bits |= (matrix.Get(8, 8) ? 1 : 0) << 7;
        bits |= (matrix.Get(7, 8) ? 1 : 0) << 8;
        for (var i = 9; i < 15; i++)
            bits |= (matrix.Get(14 - i, 8) ? 1 : 0) << i;
        return bits;
    }

    private static int ReadFormatBitsCopy2(QrMatrix matrix)
    {
        var bits = 0;
        var size = matrix.Size;
        for (var i = 0; i < 8; i++)
            bits |= (matrix.Get(size - 1 - i, 8) ? 1 : 0) << i;
        for (var i = 8; i < 15; i++)
            bits |= (matrix.Get(8, size - 15 + i) ? 1 : 0) << i;
        return bits;
    }

    private static string DecodeByteModePayload(QrMatrix matrix, QrCodeEncoder.VersionSpec spec)
    {
        var size = spec.Size;
        var formatBits = ReadFormatBitsCopy1(matrix);
        var mask = Enumerable.Range(0, 8).Single(m => QrCodeEncoder.ComputeFormatBits(m) == formatBits);

        var isFunction = BuildFunctionMap(spec);
        var totalCodewords = spec.DataCodewords + (spec.BlockCount * spec.EcCodewordsPerBlock);
        var raw = new byte[totalCodewords];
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
                    if (isFunction[y * size + x])
                        continue;

                    if (bitIndex >= totalCodewords * 8)
                        continue;

                    var bit = matrix.Get(x, y);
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
                        bit = !bit;

                    if (bit)
                        raw[bitIndex >> 3] |= (byte)(1 << (7 - (bitIndex & 7)));
                    bitIndex++;
                }
            }

            upward = !upward;
        }

        // De-interleave blocks and verify RS syndromes.
        var blockDataLen = spec.DataCodewords / spec.BlockCount;
        var data = new byte[spec.DataCodewords];
        var ecStart = spec.DataCodewords;

        for (var b = 0; b < spec.BlockCount; b++)
        {
            var codeword = new byte[blockDataLen + spec.EcCodewordsPerBlock];
            for (var i = 0; i < blockDataLen; i++)
            {
                var value = raw[i * spec.BlockCount + b];
                data[b * blockDataLen + i] = value;
                codeword[i] = value;
            }

            for (var i = 0; i < spec.EcCodewordsPerBlock; i++)
                codeword[blockDataLen + i] = raw[ecStart + (i * spec.BlockCount) + b];

            AssertZeroSyndromes(codeword, spec.EcCodewordsPerBlock);
        }

        var cursor = 0;
        var mode = ReadBits(data, ref cursor, 4);
        Assert.Equal(0b0100, mode);

        var length = ReadBits(data, ref cursor, 8);
        var bytes = new byte[length];
        for (var i = 0; i < length; i++)
            bytes[i] = (byte)ReadBits(data, ref cursor, 8);

        return Encoding.UTF8.GetString(bytes);
    }

    private static int ReadBits(byte[] data, ref int bitCursor, int count)
    {
        var value = 0;
        for (var i = 0; i < count; i++)
        {
            var bit = (data[bitCursor >> 3] >> (7 - (bitCursor & 7))) & 1;
            value = (value << 1) | bit;
            bitCursor++;
        }

        return value;
    }

    private static bool[] BuildFunctionMap(QrCodeEncoder.VersionSpec spec)
    {
        var size = spec.Size;
        var map = new bool[size * size];

        for (var i = 0; i < size; i++)
        {
            map[6 * size + i] = true;
            map[i * size + 6] = true;
        }

        MarkRect(map, size, 0, 0, 8, 8);
        MarkRect(map, size, size - 8, 0, size - 1, 8);
        MarkRect(map, size, 0, size - 8, 8, size - 1);

        if (spec.Version >= 2)
        {
            var center = size - 7;
            MarkRect(map, size, center - 2, center - 2, center + 2, center + 2);
        }

        for (var i = 0; i <= 8; i++)
        {
            map[8 * size + i] = true;
            map[i * size + 8] = true;
        }

        for (var i = 0; i < 8; i++)
            map[8 * size + (size - 1 - i)] = true;
        for (var i = 0; i < 8; i++)
            map[(size - 1 - i) * size + 8] = true;

        return map;
    }

    private static void MarkRect(bool[] map, int size, int x0, int y0, int x1, int y1)
    {
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
                map[y * size + x] = true;
        }
    }

    private static void AssertZeroSyndromes(byte[] codeword, int ecLength)
    {
        // Build independent GF(256) exp table with primitive polynomial 0x11D.
        var exp = new byte[255];
        var v = 1;
        for (var i = 0; i < 255; i++)
        {
            exp[i] = (byte)v;
            v <<= 1;
            if (v >= 256)
                v ^= 0x11D;
        }

        for (var i = 0; i < ecLength; i++)
        {
            var root = exp[i];
            byte eval = 0;
            foreach (var coeff in codeword)
                eval = (byte)(QrCodeEncoder.GfMul(eval, root) ^ coeff);
            Assert.Equal(0, eval);
        }
    }
}
