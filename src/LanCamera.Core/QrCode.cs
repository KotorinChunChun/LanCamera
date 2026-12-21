using System.Text;

namespace LanCamera.Core;

/// <summary>
/// QR code (ISO/IEC 18004) for short texts: byte mode, error correction level M, versions 1 to 10. Enough for an
/// address with a one-time code; no external library.
/// </summary>
public sealed class QrCode
{
    // Level M, versions 1..10: error correction codewords per block, and number of blocks.
    private static readonly int[] EccPerBlock = [10, 16, 26, 18, 24, 16, 18, 22, 22, 26];
    private static readonly int[] Blocks = [1, 1, 1, 2, 2, 4, 4, 4, 5, 5];

    private readonly bool[,] _dark;
    private readonly bool[,] _function;

    private QrCode(int version)
    {
        Version = version;
        Size = version * 4 + 17;
        _dark = new bool[Size, Size];
        _function = new bool[Size, Size];
    }

    public int Version { get; }
    public int Size { get; }
    public int Mask { get; private set; }

    /// <summary>True for a dark module at column x, row y.</summary>
    public bool this[int x, int y] => _dark[y, x];

    public static QrCode Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var data = Encoding.UTF8.GetBytes(text);
        for (var version = 1; version <= EccPerBlock.Length; version++)
        {
            var capacity = DataCodewords(version);
            var countBits = version < 10 ? 8 : 16;
            if (4 + countBits + data.Length * 8 > capacity * 8) continue;
            var qr = new QrCode(version);
            qr.DrawFunctionPatterns();
            qr.DrawCodewords(AddErrorCorrection(version, Pack(data, countBits, capacity)));
            qr.ChooseMask();
            return qr;
        }
        throw new ArgumentException("text is too long for a QR code", nameof(text));
    }

    private static byte[] Pack(byte[] data, int countBits, int capacity)
    {
        var bits = new List<bool>(capacity * 8);
        void Add(int value, int length)
        {
            for (var i = length - 1; i >= 0; i--) bits.Add((value >> i & 1) != 0);
        }
        Add(0b0100, 4);
        Add(data.Length, countBits);
        foreach (var b in data) Add(b, 8);
        Add(0, Math.Min(4, capacity * 8 - bits.Count));
        Add(0, (8 - bits.Count % 8) % 8);
        for (var pad = 0xEC; bits.Count < capacity * 8; pad ^= 0xEC ^ 0x11) Add(pad, 8);
        var result = new byte[capacity];
        for (var i = 0; i < bits.Count; i++) if (bits[i]) result[i / 8] |= (byte)(0x80 >> i % 8);
        return result;
    }

    private static int RawModules(int version)
    {
        var n = (16 * version + 128) * version + 64;
        if (version < 2) return n;
        var align = version / 7 + 2;
        n -= (25 * align - 10) * align - 55;
        return version >= 7 ? n - 36 : n;
    }

    private static int DataCodewords(int version) => RawModules(version) / 8 - EccPerBlock[version - 1] * Blocks[version - 1];

    private static byte[] AddErrorCorrection(int version, byte[] data)
    {
        var blocks = Blocks[version - 1];
        var ecc = EccPerBlock[version - 1];
        var raw = RawModules(version) / 8;
        var shortBlocks = blocks - raw % blocks;
        var shortData = raw / blocks - ecc;
        var generator = Generator(ecc);
        var parts = new List<(byte[] Data, byte[] Ecc)>();
        for (int i = 0, at = 0; i < blocks; i++)
        {
            var part = data[at..(at += shortData + (i < shortBlocks ? 0 : 1))];
            parts.Add((part, Remainder(part, generator)));
        }
        var result = new List<byte>(raw);
        for (var i = 0; i <= shortData; i++)
            foreach (var p in parts) if (i < p.Data.Length) result.Add(p.Data[i]);
        for (var i = 0; i < ecc; i++)
            foreach (var p in parts) result.Add(p.Ecc[i]);
        return [.. result];
    }

    private static byte[] Generator(int degree)
    {
        var g = new byte[degree];
        g[^1] = 1;
        byte root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < degree; j++)
            {
                g[j] = Multiply(g[j], root);
                if (j + 1 < degree) g[j] ^= g[j + 1];
            }
            root = Multiply(root, 2);
        }
        return g;
    }

    private static byte[] Remainder(byte[] data, byte[] generator)
    {
        var r = new byte[generator.Length];
        foreach (var b in data)
        {
            var factor = (byte)(b ^ r[0]);
            Array.Copy(r, 1, r, 0, r.Length - 1);
            r[^1] = 0;
            for (var i = 0; i < r.Length; i++) r[i] ^= Multiply(generator[i], factor);
        }
        return r;
    }

    private static byte Multiply(byte x, byte y)
    {
        var z = 0;
        for (var i = 7; i >= 0; i--)
        {
            z = z << 1 ^ (z >> 7) * 0x11D;
            z ^= (y >> i & 1) * x;
        }
        return (byte)z;
    }

    private void Function(int x, int y, bool dark)
    {
        _dark[y, x] = dark;
        _function[y, x] = true;
    }

    private void DrawFunctionPatterns()
    {
        for (var i = 0; i < Size; i++)
        {
            Function(6, i, i % 2 == 0);
            Function(i, 6, i % 2 == 0);
        }
        foreach (var (cx, cy) in new[] { (3, 3), (Size - 4, 3), (3, Size - 4) })
            for (var dy = -4; dy <= 4; dy++)
                for (var dx = -4; dx <= 4; dx++)
                {
                    var (x, y) = (cx + dx, cy + dy);
                    if (x < 0 || y < 0 || x >= Size || y >= Size) continue;
                    Function(x, y, Math.Max(Math.Abs(dx), Math.Abs(dy)) is not (2 or 4));
                }
        var align = AlignmentPositions();
        for (var i = 0; i < align.Length; i++)
            for (var j = 0; j < align.Length; j++)
            {
                var last = align.Length - 1;
                if ((i == 0 && j == 0) || (i == 0 && j == last) || (i == last && j == 0)) continue; // finder corners
                for (var dy = -2; dy <= 2; dy++)
                    for (var dx = -2; dx <= 2; dx++)
                        Function(align[i] + dx, align[j] + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            }
        DrawFormat(0);
        DrawVersion();
    }

    private int[] AlignmentPositions()
    {
        if (Version == 1) return [];
        var count = Version / 7 + 2;
        var step = (Version * 4 + count * 2 + 1) / (count * 2 - 2) * 2;
        var result = new int[count];
        result[0] = 6;
        for (int i = count - 1, pos = Size - 7; i >= 1; i--, pos -= step) result[i] = pos;
        return result;
    }

    private void DrawFormat(int mask)
    {
        var data = mask; // level M = 00
        var rem = data;
        for (var i = 0; i < 10; i++) rem = rem << 1 ^ (rem >> 9) * 0x537;
        var bits = (data << 10 | rem) ^ 0x5412;
        bool Bit(int i) => (bits >> i & 1) != 0;
        for (var i = 0; i <= 5; i++) Function(8, i, Bit(i));
        Function(8, 7, Bit(6));
        Function(8, 8, Bit(7));
        Function(7, 8, Bit(8));
        for (var i = 9; i < 15; i++) Function(14 - i, 8, Bit(i));
        for (var i = 0; i < 8; i++) Function(Size - 1 - i, 8, Bit(i));
        for (var i = 8; i < 15; i++) Function(8, Size - 15 + i, Bit(i));
        Function(8, Size - 8, true);
    }

    private void DrawVersion()
    {
        if (Version < 7) return;
        var rem = Version;
        for (var i = 0; i < 12; i++) rem = rem << 1 ^ (rem >> 11) * 0x1F25;
        var bits = Version << 12 | rem;
        for (var i = 0; i < 18; i++)
        {
            var dark = (bits >> i & 1) != 0;
            Function(Size - 11 + i % 3, i / 3, dark);
            Function(i / 3, Size - 11 + i % 3, dark);
        }
    }

    private void DrawCodewords(byte[] codewords)
    {
        var i = 0;
        for (var right = Size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (var vertical = 0; vertical < Size; vertical++)
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    var y = (right + 1 & 2) == 0 ? Size - 1 - vertical : vertical;
                    if (_function[y, x] || i >= codewords.Length * 8) continue;
                    _dark[y, x] = (codewords[i / 8] >> 7 - i % 8 & 1) != 0;
                    i++;
                }
        }
    }

    internal static bool MaskBit(int mask, int x, int y) => mask switch
    {
        0 => (x + y) % 2 == 0,
        1 => y % 2 == 0,
        2 => x % 3 == 0,
        3 => (x + y) % 3 == 0,
        4 => (x / 3 + y / 2) % 2 == 0,
        5 => x * y % 2 + x * y % 3 == 0,
        6 => (x * y % 2 + x * y % 3) % 2 == 0,
        _ => ((x + y) % 2 + x * y % 3) % 2 == 0,
    };

    private void ApplyMask(int mask)
    {
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
                if (!_function[y, x]) _dark[y, x] ^= MaskBit(mask, x, y);
    }

    private void ChooseMask()
    {
        var best = int.MaxValue;
        for (var mask = 0; mask < 8; mask++)
        {
            ApplyMask(mask);
            DrawFormat(mask);
            var penalty = Penalty();
            if (penalty < best) (best, Mask) = (penalty, mask);
            ApplyMask(mask); // undo
        }
        ApplyMask(Mask);
        DrawFormat(Mask);
    }

    private int Penalty()
    {
        var total = 0;
        var dark = 0;
        for (var line = 0; line < Size; line++)
            foreach (var row in new[] { true, false })
            {
                bool At(int i) => i >= 0 && i < Size && (row ? _dark[line, i] : _dark[i, line]);
                var run = 0;
                for (var i = 0; i < Size; i++)
                {
                    run = i > 0 && At(i) == At(i - 1) ? run + 1 : 1;
                    if (run == 5) total += 3;
                    else if (run > 5) total++;
                    // Finder-like 1:1:3:1:1 with four light modules on one side (outside the symbol is light).
                    if (At(i) && !At(i + 1) && At(i + 2) && At(i + 3) && At(i + 4) && !At(i + 5) && At(i + 6) &&
                        ((!At(i - 1) && !At(i - 2) && !At(i - 3) && !At(i - 4)) || (!At(i + 7) && !At(i + 8) && !At(i + 9) && !At(i + 10)))) total += 40;
                }
            }
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                if (_dark[y, x]) dark++;
                if (x + 1 < Size && y + 1 < Size && _dark[y, x] == _dark[y, x + 1] && _dark[y, x] == _dark[y + 1, x] && _dark[y, x] == _dark[y + 1, x + 1]) total += 3;
            }
        return total + Math.Abs(dark * 20 - Size * Size * 10) / (Size * Size) * 10;
    }
}
