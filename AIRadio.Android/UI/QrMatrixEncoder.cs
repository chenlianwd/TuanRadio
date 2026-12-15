using System;
using System.Collections.Generic;
using System.Text;

namespace AIRadio.Android.UI;

/// <summary>
/// 零依赖纯托管 ISO/IEC 18004 二维码矩阵编码器（Byte 模式、纠错等级 L、支持 Version 1–10，最多 271 UTF-8 字节）。
/// 专用于将网易云扫码登录 URL 本地绘制为标准可扫二维码，不引入额外 NuGet 包、无反射、兼容 Release 严格裁剪。
/// 算法移植自 Project Nayuki QR-Code-generator (https://github.com/nayuki/QR-Code-generator) 的
/// java/src/main/java/io/nayuki/qrcodegen/QrCode.java — Copyright (c) Project Nayuki. (MIT License)。
/// </summary>
internal static class QrMatrixEncoder
{
    // ISO/IEC 18004 Table 9 — Error Correction Level L (Version 1..10):
    // (TotalCodewords, EcCodewordsPerBlock, Group1Blocks, Group1DataCw, Group2Blocks, Group2DataCw)
    private static readonly (int Total, int EcPerBlock, int G1Blocks, int G1Data, int G2Blocks, int G2Data)[] VersionTableL =
    [
        default, // 0 unused
        (26,  7, 1, 19, 0, 0),   // V1  (21x21, max 17 bytes)
        (44, 10, 1, 34, 0, 0),   // V2  (25x25, max 32 bytes)
        (70, 15, 1, 55, 0, 0),   // V3  (29x29, max 53 bytes)
        (100, 20, 1, 80, 0, 0),  // V4  (33x33, max 78 bytes)
        (134, 26, 1, 108, 0, 0), // V5  (37x37, max 106 bytes)
        (172, 18, 2, 68, 0, 0),  // V6  (41x41, max 134 bytes)
        (196, 20, 2, 78, 0, 0),  // V7  (45x45, max 154 bytes)
        (242, 24, 2, 97, 0, 0),  // V8  (49x49, max 192 bytes)
        (292, 30, 2, 116, 0, 0), // V9  (53x53, max 230 bytes)
        (346, 18, 2, 68, 2, 69), // V10 (57x57, max 271 bytes)
    ];

    // ISO/IEC 18004 Table E.1 — Alignment pattern center coordinates (Version 1..10)
    private static readonly int[][] AlignmentCenters =
    [
        [],
        [],
        [6, 18],
        [6, 22],
        [6, 26],
        [6, 30],
        [6, 34],
        [6, 22, 38],
        [6, 24, 42],
        [6, 26, 46],
        [6, 28, 50],
    ];

    // Precomputed 15-bit format info for ECL = L (01) and Mask 0..7 (with BCH(15,5) + XOR 0x5412)
    private static readonly int[] FormatInfoL =
    [
        0x77C4, 0x72F3, 0x7DAA, 0x789D, 0x662F, 0x6318, 0x6C41, 0x6976
    ];

    // Precomputed 18-bit version info for Version 7..10
    private static readonly int[] VersionInfo =
    [
        0, 0, 0, 0, 0, 0, 0,
        0x07C94, // V7
        0x085BC, // V8
        0x09A99, // V9
        0x0A4D3, // V10
    ];

    public static bool[,]? Encode(string text)
    {
        if (string.IsNullOrEmpty(text))
            return null;

        var payload = Encoding.UTF8.GetBytes(text);
        var version = SelectVersion(payload.Length);
        if (version < 0)
            return null;

        var spec = VersionTableL[version];
        var totalDataCw = spec.G1Blocks * spec.G1Data + spec.G2Blocks * spec.G2Data;
        var dataCodewords = BuildDataCodewords(payload, version, totalDataCw);
        var finalCodewords = InterleaveWithEcc(dataCodewords, spec);

        var size = 17 + 4 * version;
        var baseMatrix = new bool[size, size];
        var isFunction = new bool[size, size];

        DrawFunctionPatterns(baseMatrix, isFunction, version, size);
        PlaceDataBits(baseMatrix, isFunction, finalCodewords, size);

        // 选惩罚分最低的掩码（0..7）
        bool[,]? best = null;
        var bestPenalty = int.MaxValue;
        for (var mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[,])baseMatrix.Clone();
            ApplyMask(candidate, isFunction, mask, size);
            DrawFormatBits(candidate, FormatInfoL[mask], size);
            var penalty = EvaluatePenalty(candidate, size);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                best = candidate;
            }
        }

        return best;
    }

    private static int SelectVersion(int byteCount)
    {
        for (var v = 1; v < VersionTableL.Length; v++)
        {
            var spec = VersionTableL[v];
            var totalDataBits = (spec.G1Blocks * spec.G1Data + spec.G2Blocks * spec.G2Data) * 8;
            var countBits = v <= 9 ? 8 : 16;
            var neededBits = 4 + countBits + byteCount * 8;
            if (neededBits <= totalDataBits)
                return v;
        }
        return -1;
    }

    private static byte[] BuildDataCodewords(byte[] payload, int version, int totalDataCw)
    {
        var bits = new List<bool>(totalDataCw * 8);
        AppendBits(bits, 0b0100, 4); // Byte mode indicator
        AppendBits(bits, payload.Length, version <= 9 ? 8 : 16);
        foreach (var b in payload)
            AppendBits(bits, b, 8);

        var maxBits = totalDataCw * 8;
        var terminator = Math.Min(4, maxBits - bits.Count);
        AppendBits(bits, 0, terminator);
        while (bits.Count % 8 != 0)
            bits.Add(false);

        var bytes = new byte[totalDataCw];
        var byteLen = bits.Count / 8;
        for (var i = 0; i < byteLen; i++)
        {
            byte val = 0;
            for (var bit = 0; bit < 8; bit++)
                if (bits[i * 8 + bit])
                    val |= (byte)(1 << (7 - bit));
            bytes[i] = val;
        }

        byte pad = 0xEC;
        for (var i = byteLen; i < totalDataCw; i++)
        {
            bytes[i] = pad;
            pad = pad == 0xEC ? (byte)0x11 : (byte)0xEC;
        }
        return bytes;
    }

    private static void AppendBits(List<bool> bits, int value, int length)
    {
        for (var i = length - 1; i >= 0; i--)
            bits.Add(((value >> i) & 1) != 0);
    }

    private static byte[] InterleaveWithEcc(
        byte[] data,
        (int Total, int EcPerBlock, int G1Blocks, int G1Data, int G2Blocks, int G2Data) spec)
    {
        var totalBlocks = spec.G1Blocks + spec.G2Blocks;
        var dataBlocks = new byte[totalBlocks][];
        var ecBlocks = new byte[totalBlocks][];
        var generator = BuildRsGenerator(spec.EcPerBlock);

        var offset = 0;
        for (var b = 0; b < totalBlocks; b++)
        {
            var len = b < spec.G1Blocks ? spec.G1Data : spec.G2Data;
            var block = new byte[len];
            Buffer.BlockCopy(data, offset, block, 0, len);
            offset += len;
            dataBlocks[b] = block;
            ecBlocks[b] = ComputeRsRemainder(block, generator, spec.EcPerBlock);
        }

        var result = new List<byte>(spec.Total);
        var maxDataLen = Math.Max(spec.G1Data, spec.G2Data);
        for (var i = 0; i < maxDataLen; i++)
            for (var b = 0; b < totalBlocks; b++)
                if (i < dataBlocks[b].Length)
                    result.Add(dataBlocks[b][i]);

        for (var i = 0; i < spec.EcPerBlock; i++)
            for (var b = 0; b < totalBlocks; b++)
                result.Add(ecBlocks[b][i]);

        return result.ToArray();
    }

    private static byte[] BuildRsGenerator(int degree)
    {
        var poly = new byte[degree];
        poly[degree - 1] = 1;
        byte root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < degree; j++)
            {
                poly[j] = GfMul(poly[j], root);
                if (j + 1 < degree)
                    poly[j] ^= poly[j + 1];
            }
            root = GfMul(root, 0x02);
        }
        return poly;
    }

    private static byte[] ComputeRsRemainder(byte[] data, byte[] generator, int degree)
    {
        var rem = new byte[degree];
        foreach (var b in data)
        {
            var factor = (byte)(b ^ rem[0]);
            Buffer.BlockCopy(rem, 1, rem, 0, degree - 1);
            rem[degree - 1] = 0;
            for (var i = 0; i < degree; i++)
                rem[i] ^= GfMul(generator[i], factor);
        }
        return rem;
    }

    private static byte GfMul(byte x, byte y)
    {
        int z = 0;
        for (var i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    private static void DrawFunctionPatterns(bool[,] matrix, bool[,] isFunction, int version, int size)
    {
        // Timing patterns
        for (var i = 0; i < size; i++)
        {
            SetFunc(matrix, isFunction, 6, i, i % 2 == 0);
            SetFunc(matrix, isFunction, i, 6, i % 2 == 0);
        }

        // Finder patterns + separators
        DrawFinder(matrix, isFunction, 3, 3, size);
        DrawFinder(matrix, isFunction, size - 4, 3, size);
        DrawFinder(matrix, isFunction, 3, size - 4, size);

        // Alignment patterns
        var centers = AlignmentCenters[version];
        foreach (var cy in centers)
        {
            foreach (var cx in centers)
            {
                if ((cx == 6 && cy == 6) ||
                    (cx == 6 && cy == size - 7) ||
                    (cx == size - 7 && cy == 6))
                    continue;
                DrawAlignment(matrix, isFunction, cx, cy);
            }
        }

        // Reserve format info areas + dark module
        for (var i = 0; i <= 8; i++)
        {
            if (i != 6)
            {
                SetFunc(matrix, isFunction, 8, i, false);
                SetFunc(matrix, isFunction, i, 8, false);
            }
        }
        for (var i = 0; i < 8; i++)
            SetFunc(matrix, isFunction, size - 1 - i, 8, false);
        for (var i = 0; i < 7; i++)
            SetFunc(matrix, isFunction, 8, size - 1 - i, false);
        SetFunc(matrix, isFunction, 8, size - 8, true); // Dark module

        // Version info (Version >= 7)
        if (version >= 7)
        {
            var bits = VersionInfo[version];
            for (var i = 0; i < 18; i++)
            {
                var dark = ((bits >> i) & 1) != 0;
                var a = size - 11 + i % 3;
                var b = i / 3;
                SetFunc(matrix, isFunction, a, b, dark);
                SetFunc(matrix, isFunction, b, a, dark);
            }
        }
    }

    private static void DrawFinder(bool[,] matrix, bool[,] isFunction, int cx, int cy, int size)
    {
        for (var dy = -4; dy <= 4; dy++)
        {
            for (var dx = -4; dx <= 4; dx++)
            {
                var x = cx + dx;
                var y = cy + dy;
                if (x < 0 || x >= size || y < 0 || y >= size)
                    continue;
                var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                SetFunc(matrix, isFunction, x, y, dist != 2 && dist != 4);
            }
        }
    }

    private static void DrawAlignment(bool[,] matrix, bool[,] isFunction, int cx, int cy)
    {
        for (var dy = -2; dy <= 2; dy++)
            for (var dx = -2; dx <= 2; dx++)
                SetFunc(matrix, isFunction, cx + dx, cy + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
    }

    private static void SetFunc(bool[,] matrix, bool[,] isFunction, int x, int y, bool dark)
    {
        matrix[y, x] = dark;
        isFunction[y, x] = true;
    }

    private static void PlaceDataBits(bool[,] matrix, bool[,] isFunction, byte[] codewords, int size)
    {
        var bitIdx = 0;
        var totalBits = codewords.Length * 8;
        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
                right = 5;
            var upward = ((right + 1) & 2) == 0;
            for (var vert = 0; vert < size; vert++)
            {
                var y = upward ? size - 1 - vert : vert;
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    if (isFunction[y, x])
                        continue;
                    var dark = false;
                    if (bitIdx < totalBits)
                    {
                        dark = ((codewords[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        bitIdx++;
                    }
                    matrix[y, x] = dark;
                }
            }
        }
    }

    private static void ApplyMask(bool[,] matrix, bool[,] isFunction, int mask, int size)
    {
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                if (isFunction[y, x])
                    continue;
                var invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (x / 3 + y / 2) % 2 == 0,
                    5 => x * y % 2 + x * y % 3 == 0,
                    6 => (x * y % 2 + x * y % 3) % 2 == 0,
                    _ => ((x + y) % 2 + x * y % 3) % 2 == 0
                };
                if (invert)
                    matrix[y, x] = !matrix[y, x];
            }
        }
    }

    private static void DrawFormatBits(bool[,] matrix, int formatBits, int size)
    {
        // Top-left copy
        for (var i = 0; i <= 5; i++)
            matrix[i, 8] = ((formatBits >> i) & 1) != 0;
        matrix[7, 8] = ((formatBits >> 6) & 1) != 0;
        matrix[8, 8] = ((formatBits >> 7) & 1) != 0;
        matrix[8, 7] = ((formatBits >> 8) & 1) != 0;
        for (var i = 9; i < 15; i++)
            matrix[8, 14 - i] = ((formatBits >> i) & 1) != 0;

        // Top-right & bottom-left copy
        for (var i = 0; i < 8; i++)
            matrix[8, size - 1 - i] = ((formatBits >> i) & 1) != 0;
        for (var i = 8; i < 15; i++)
            matrix[size - 15 + i, 8] = ((formatBits >> i) & 1) != 0;
        matrix[size - 8, 8] = true;
    }

    private static int EvaluatePenalty(bool[,] m, int size)
    {
        var penalty = 0;
        // Rule 1: runs of 5+ same color in rows and columns
        for (var y = 0; y < size; y++)
        {
            var runColor = m[y, 0];
            var runLen = 1;
            for (var x = 1; x < size; x++)
            {
                if (m[y, x] == runColor)
                {
                    runLen++;
                    if (runLen == 5) penalty += 3;
                    else if (runLen > 5) penalty += 1;
                }
                else
                {
                    runColor = m[y, x];
                    runLen = 1;
                }
            }
        }
        for (var x = 0; x < size; x++)
        {
            var runColor = m[0, x];
            var runLen = 1;
            for (var y = 1; y < size; y++)
            {
                if (m[y, x] == runColor)
                {
                    runLen++;
                    if (runLen == 5) penalty += 3;
                    else if (runLen > 5) penalty += 1;
                }
                else
                {
                    runColor = m[y, x];
                    runLen = 1;
                }
            }
        }

        // Rule 2: 2x2 blocks of same color
        for (var y = 0; y < size - 1; y++)
            for (var x = 0; x < size - 1; x++)
                if (m[y, x] == m[y, x + 1] && m[y, x] == m[y + 1, x] && m[y, x] == m[y + 1, x + 1])
                    penalty += 3;

        // Rule 3: finder-like 1:1:3:1:1 pattern with 4 light modules on either side
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x <= size - 11; x++)
            {
                if (IsFinderLikeRow(m, y, x))
                    penalty += 40;
            }
        }
        for (var x = 0; x < size; x++)
        {
            for (var y = 0; y <= size - 11; y++)
            {
                if (IsFinderLikeCol(m, x, y))
                    penalty += 40;
            }
        }

        // Rule 4: dark/light balance
        var dark = 0;
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
                if (m[y, x]) dark++;
        var total = size * size;
        var k = Math.Abs(dark * 20 - total * 10) / total;
        penalty += k * 10;
        return penalty;
    }

    private static bool IsFinderLikeRow(bool[,] m, int y, int x)
        => (m[y, x] && !m[y, x + 1] && m[y, x + 2] && m[y, x + 3] && m[y, x + 4] && !m[y, x + 5] && m[y, x + 6]
            && !m[y, x + 7] && !m[y, x + 8] && !m[y, x + 9] && !m[y, x + 10])
           || (!m[y, x] && !m[y, x + 1] && !m[y, x + 2] && !m[y, x + 3]
               && m[y, x + 4] && !m[y, x + 5] && m[y, x + 6] && m[y, x + 7] && m[y, x + 8] && !m[y, x + 9] && m[y, x + 10]);

    private static bool IsFinderLikeCol(bool[,] m, int x, int y)
        => (m[y, x] && !m[y + 1, x] && m[y + 2, x] && m[y + 3, x] && m[y + 4, x] && !m[y + 5, x] && m[y + 6, x]
            && !m[y + 7, x] && !m[y + 8, x] && !m[y + 9, x] && !m[y + 10, x])
           || (!m[y, x] && !m[y + 1, x] && !m[y + 2, x] && !m[y + 3, x]
               && m[y + 4, x] && !m[y + 5, x] && m[y + 6, x] && m[y + 7, x] && m[y + 8, x] && !m[y + 9, x] && m[y + 10, x]);
}
