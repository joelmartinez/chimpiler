using System.Numerics;
using System.Security.Cryptography;

namespace Chimpiler.Bridge;

/// <summary>
/// Ed25519 verification only (RFC 8032), a direct port of the reference
/// maths in the Mac command bridge's tested Python job format
/// (hidden spec: jobformat.py). The Mac side never signs, so signing is
/// deliberately not implemented here: the private key lives only on the
/// publisher side. BigInteger arithmetic is ample for one verify per
/// human-paced command.
/// </summary>
public static class Ed25519
{
    private static readonly BigInteger Q = (BigInteger.One << 255) - 19;
    private static readonly BigInteger L = (BigInteger.One << 252) +
        BigInteger.Parse("27742317777372353535851937790883648493");
    private static readonly BigInteger D = Mod(-121665 * ModInverse(121666));
    private static readonly BigInteger I = BigInteger.ModPow(2, (Q - 1) / 4, Q);
    private static readonly (BigInteger X, BigInteger Y) B = BasePoint();
    private static readonly (BigInteger X, BigInteger Y) Identity = (BigInteger.Zero, BigInteger.One);

    private static BigInteger Mod(BigInteger a) => ((a % Q) + Q) % Q;

    private static BigInteger ModInverse(BigInteger a) => BigInteger.ModPow(Mod(a), Q - 2, Q);

    private static (BigInteger X, BigInteger Y) BasePoint()
    {
        var y = Mod(4 * ModInverse(5));
        return (XRecover(y), y);
    }

    private static BigInteger XRecover(BigInteger y)
    {
        var xx = Mod((y * y - 1) * ModInverse(D * y * y + 1));
        var x = BigInteger.ModPow(xx, (Q + 3) / 8, Q);
        if (Mod(x * x - xx) != BigInteger.Zero)
        {
            x = Mod(x * I);
        }
        if (!x.IsEven)
        {
            x = Q - x;
        }
        return x;
    }

    private static (BigInteger X, BigInteger Y) Edwards(
        (BigInteger X, BigInteger Y) p, (BigInteger X, BigInteger Y) q)
    {
        var denom = ModInverse(1 + D * p.X * q.X * p.Y * q.Y);
        var x3 = Mod((p.X * q.Y + q.X * p.Y) * denom);
        var denom2 = ModInverse(1 - D * p.X * q.X * p.Y * q.Y);
        var y3 = Mod((p.Y * q.Y + p.X * q.X) * denom2);
        return (x3, y3);
    }

    private static (BigInteger X, BigInteger Y) ScalarMult((BigInteger X, BigInteger Y) point, BigInteger e)
    {
        var result = Identity;
        var addend = point;
        while (e > BigInteger.Zero)
        {
            if (!e.IsEven)
            {
                result = Edwards(result, addend);
            }
            addend = Edwards(addend, addend);
            e >>= 1;
        }
        return result;
    }

    private static BigInteger DecodeInt(ReadOnlySpan<byte> s) =>
        new(s, isUnsigned: true, isBigEndian: false);

    private static (BigInteger X, BigInteger Y) DecodePoint(ReadOnlySpan<byte> s)
    {
        if (s.Length != 32)
        {
            throw new ArgumentException("bad point length");
        }
        // y is the low 255 bits (little-endian); bit 255 is the x sign.
        var yBytes = s.ToArray();
        var sign = (yBytes[31] >> 7) & 1;
        yBytes[31] &= 0x7f;
        var y = DecodeInt(yBytes);
        var x = XRecover(y);
        if ((x & 1) != sign)
        {
            x = Q - x;
        }
        var p = (x, y);
        if (!IsOnCurve(p))
        {
            throw new ArgumentException("point not on curve");
        }
        return p;
    }

    private static bool IsOnCurve((BigInteger X, BigInteger Y) p) =>
        Mod(-p.X * p.X + p.Y * p.Y - 1 - D * p.X * p.X * p.Y * p.Y) == BigInteger.Zero;

    private static BigInteger Hint(ReadOnlySpan<byte> m)
    {
        var hash = SHA512.HashData(m);
        return new BigInteger(hash, isUnsigned: true, isBigEndian: false);
    }

    /// <summary>Verify a 64-byte Ed25519 signature. Never throws on bad input.</summary>
    public static bool Verify(byte[] publicKey32, byte[] message, byte[] signature64)
    {
        if (publicKey32.Length != 32 || signature64.Length != 64)
        {
            return false;
        }
        (BigInteger X, BigInteger Y) a;
        (BigInteger X, BigInteger Y) r;
        try
        {
            a = DecodePoint(publicKey32);
            r = DecodePoint(signature64.AsSpan(0, 32));
        }
        catch
        {
            return false;
        }
        var s = DecodeInt(signature64.AsSpan(32));
        if (s >= L)
        {
            return false;
        }
        var hInput = new byte[32 + 32 + message.Length];
        signature64.AsSpan(0, 32).CopyTo(hInput);
        publicKey32.CopyTo(hInput, 32);
        message.CopyTo(hInput, 64);
        var h = Hint(hInput) % L;
        var left = ScalarMult(B, s);
        var right = Edwards(r, ScalarMult(a, h));
        return left == right;
    }
}
