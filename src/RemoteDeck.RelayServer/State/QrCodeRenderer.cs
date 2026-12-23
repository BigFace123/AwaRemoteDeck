using System.Text;

namespace RemoteDeck.RelayServer.State;

/// <summary>
/// Minimal pure-managed QR Code (Byte mode, ECC Level L, Versions 1-6) renderer.
/// NativeAOT-safe with zero external dependencies.
/// </summary>
public static class QrCodeRenderer {
    // Version capacity in bytes (ECC Level L, byte mode) for versions 1..6.
    private static readonly int[] DataCodewords = [0, 19, 34, 55, 80, 108, 136];
    private static readonly int[] EccCodewords = [0, 7, 10, 15, 20, 26, 36]; // single block for v1-v5; v6 has 2 blocks of 18
    private static readonly int[] BlockCount = [0, 1, 1, 1, 1, 1, 2];
    private static readonly int[][] AlignmentPositions = [
        [],
        [],
        [6, 18],
        [6, 22],
        [6, 26],
        [6, 30],
        [6, 34]
    ];

    public static bool[,] Encode(string text) {
        byte[] payload = Encoding.UTF8.GetBytes(text);
        int version = 0;
        for (int v = 1; v <= 6; v++) {
            // Byte mode indicator (4 bits) + char count (8 bits) + payload + terminator (up to 4 bits)
            if (payload.Length + 2 <= DataCodewords[v]) {
                version = v;
                break;
            }
        }

        if (version == 0) {
            throw new ArgumentException("QR payload exceeds supported version 6 capacity.", nameof(text));
        }

        int totalData = DataCodewords[version];
        var bits = new List<bool>(totalData * 8);
        AppendBits(bits, 0b0100, 4); // Byte mode
        AppendBits(bits, payload.Length, 8);
        foreach (byte b in payload) {
            AppendBits(bits, b, 8);
        }

        int remainingBits = Math.Min(4, totalData * 8 - bits.Count);
        AppendBits(bits, 0, remainingBits);
        while (bits.Count % 8 != 0) {
            bits.Add(false);
        }

        var dataBytes = new byte[totalData];
        for (int i = 0; i < bits.Count / 8; i++) {
            byte val = 0;
            for (int j = 0; j < 8; j++) {
                val = (byte)((val << 1) | (bits[i * 8 + j] ? 1 : 0));
            }

            dataBytes[i] = val;
        }

        byte[] pad = [0xEC, 0x11];
        for (int i = bits.Count / 8, p = 0; i < totalData; i++, p++) {
            dataBytes[i] = pad[p & 1];
        }

        int blocks = BlockCount[version];
        int dataPerBlock = totalData / blocks;
        int eccPerBlock = EccCodewords[version] / blocks;

        var interleaved = new List<byte>(totalData + EccCodewords[version]);
        var blockData = new byte[blocks][];
        var blockEcc = new byte[blocks][];
        for (int b = 0; b < blocks; b++) {
            blockData[b] = new byte[dataPerBlock];
            Array.Copy(dataBytes, b * dataPerBlock, blockData[b], 0, dataPerBlock);
            blockEcc[b] = ComputeReedSolomon(blockData[b], eccPerBlock);
        }

        for (int i = 0; i < dataPerBlock; i++) {
            for (int b = 0; b < blocks; b++) {
                interleaved.Add(blockData[b][i]);
            }
        }

        for (int i = 0; i < eccPerBlock; i++) {
            for (int b = 0; b < blocks; b++) {
                interleaved.Add(blockEcc[b][i]);
            }
        }

        int size = 17 + version * 4;
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];

        DrawFinder(modules, isFunction, 0, 0);
        DrawFinder(modules, isFunction, size - 7, 0);
        DrawFinder(modules, isFunction, 0, size - 7);

        for (int i = 8; i < size - 8; i++) {
            bool dark = i % 2 == 0;
            SetFunction(modules, isFunction, i, 6, dark);
            SetFunction(modules, isFunction, 6, i, dark);
        }

        var aligns = AlignmentPositions[version];
        foreach (int ay in aligns) {
            foreach (int ax in aligns) {
                if ((ax == 6 && ay == 6) || (ax == 6 && ay == size - 7) || (ax == size - 7 && ay == 6)) {
                    continue;
                }

                DrawAlignment(modules, isFunction, ax, ay);
            }
        }

        SetFunction(modules, isFunction, 8, size - 8, true); // Dark module
        ReserveFormatInfo(isFunction, size);

        // Place data bits (zigzag from bottom-right).
        int bitIndex = 0;
        int totalBits = interleaved.Count * 8;
        bool upward = true;
        for (int right = size - 1; right >= 1; right -= 2) {
            if (right == 6) {
                right = 5;
            }

            for (int vert = 0; vert < size; vert++) {
                int y = upward ? size - 1 - vert : vert;
                for (int j = 0; j < 2; j++) {
                    int x = right - j;
                    if (isFunction[y, x]) {
                        continue;
                    }

                    bool dark = false;
                    if (bitIndex < totalBits) {
                        dark = ((interleaved[bitIndex >> 3] >> (7 - (bitIndex & 7))) & 1) != 0;
                        bitIndex++;
                    }

                    // Apply mask 0: (x + y) % 2 == 0
                    if ((x + y) % 2 == 0) {
                        dark = !dark;
                    }

                    modules[y, x] = dark;
                }
            }

            upward = !upward;
        }

        // Format info for ECC Level L (01) + Mask 0 (000) => 0x77C4
        WriteFormatBits(modules, size, 0x77C4);
        return modules;
    }

    public static string RenderAscii(bool[,] matrix, int quietZone = 4) {
        int size = matrix.GetLength(0);
        var sb = new StringBuilder();
        for (int y = -quietZone; y < size + quietZone; y++) {
            for (int x = -quietZone; x < size + quietZone; x++) {
                bool dark = y >= 0 && y < size && x >= 0 && x < size && matrix[y, x];
                sb.Append(dark ? "██" : "  ");
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static string RenderSvg(bool[,] matrix, int quietZone = 4, int scale = 6) {
        int size = matrix.GetLength(0);
        int dim = (size + quietZone * 2) * scale;
        var sb = new StringBuilder();
        sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {dim} {dim}\" width=\"{dim}\" height=\"{dim}\" shape-rendering=\"crispEdges\">");
        sb.Append($"<rect width=\"100%\" height=\"100%\" fill=\"#ffffff\"/>");
        sb.Append("<path d=\"");
        for (int y = 0; y < size; y++) {
            for (int x = 0; x < size; x++) {
                if (matrix[y, x]) {
                    int px = (x + quietZone) * scale;
                    int py = (y + quietZone) * scale;
                    sb.Append($"M{px},{py}h{scale}v{scale}h-{scale}z");
                }
            }
        }

        sb.Append("\" fill=\"#000000\"/></svg>");
        return sb.ToString();
    }

    private static void AppendBits(List<bool> bits, int value, int count) {
        for (int i = count - 1; i >= 0; i--) {
            bits.Add(((value >> i) & 1) != 0);
        }
    }

    private static void SetFunction(bool[,] modules, bool[,] isFunction, int x, int y, bool dark) {
        modules[y, x] = dark;
        isFunction[y, x] = true;
    }

    private static void DrawFinder(bool[,] modules, bool[,] isFunction, int x0, int y0) {
        int size = modules.GetLength(0);
        for (int dy = -1; dy <= 7; dy++) {
            for (int dx = -1; dx <= 7; dx++) {
                int x = x0 + dx;
                int y = y0 + dy;
                if (x < 0 || y < 0 || x >= size || y >= size) {
                    continue;
                }

                bool inBox = dx is >= 0 and <= 6 && dy is >= 0 and <= 6;
                bool dark = inBox && (dx == 0 || dx == 6 || dy == 0 || dy == 6 || (dx is >= 2 and <= 4 && dy is >= 2 and <= 4));
                SetFunction(modules, isFunction, x, y, dark);
            }
        }
    }

    private static void DrawAlignment(bool[,] modules, bool[,] isFunction, int cx, int cy) {
        for (int dy = -2; dy <= 2; dy++) {
            for (int dx = -2; dx <= 2; dx++) {
                int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                SetFunction(modules, isFunction, cx + dx, cy + dy, dist != 1);
            }
        }
    }

    private static void ReserveFormatInfo(bool[,] isFunction, int size) {
        for (int i = 0; i <= 8; i++) {
            if (i != 6) {
                isFunction[8, i] = true;
                isFunction[i, 8] = true;
            }
        }

        for (int i = 0; i < 8; i++) {
            isFunction[8, size - 1 - i] = true;
            isFunction[size - 1 - i, 8] = true;
        }
    }

    private static void WriteFormatBits(bool[,] modules, int size, int formatBits) {
        for (int i = 0; i <= 5; i++) {
            modules[8, i] = ((formatBits >> (14 - i)) & 1) != 0;
        }

        modules[8, 7] = ((formatBits >> 8) & 1) != 0;
        modules[8, 8] = ((formatBits >> 7) & 1) != 0;
        modules[7, 8] = ((formatBits >> 6) & 1) != 0;

        for (int i = 0; i <= 5; i++) {
            modules[5 - i, 8] = ((formatBits >> (5 - i)) & 1) != 0;
        }

        for (int i = 0; i < 8; i++) {
            modules[size - 1 - i, 8] = ((formatBits >> i) & 1) != 0;
        }

        for (int i = 0; i < 7; i++) {
            modules[8, size - 7 + i] = ((formatBits >> (6 - i)) & 1) != 0;
        }
    }

    private static byte[] ComputeReedSolomon(byte[] data, int eccLen) {
        byte[] generator = BuildGenerator(eccLen);
        byte[] result = new byte[eccLen];
        foreach (byte b in data) {
            byte factor = (byte)(b ^ result[0]);
            Array.Copy(result, 1, result, 0, eccLen - 1);
            result[eccLen - 1] = 0;
            for (int i = 0; i < eccLen; i++) {
                result[i] ^= GfMultiply(generator[i], factor);
            }
        }

        return result;
    }

    private static byte[] BuildGenerator(int degree) {
        byte[] result = new byte[degree];
        result[degree - 1] = 1;
        byte root = 1;
        for (int i = 0; i < degree; i++) {
            for (int j = 0; j < degree; j++) {
                result[j] = GfMultiply(result[j], root);
                if (j + 1 < degree) {
                    result[j] ^= result[j + 1];
                }
            }

            root = GfMultiply(root, 0x02);
        }

        return result;
    }

    private static byte GfMultiply(byte a, byte b) {
        int r = 0;
        for (int i = 7; i >= 0; i--) {
            r = (r << 1) ^ ((r >> 7) * 0x11D);
            r ^= ((b >> i) & 1) * a;
        }

        return (byte)r;
    }
}
