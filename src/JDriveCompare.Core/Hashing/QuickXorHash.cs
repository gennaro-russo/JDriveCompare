using System.Security.Cryptography;

namespace JDriveCompare.Core.Hashing;

/// <summary>
/// QuickXorHash di OneDrive (algoritmo pubblicato da Microsoft).
/// L'output in esadecimale minuscolo coincide con quello di rclone hashsum quickxor.
/// </summary>
public sealed class QuickXorHash : HashAlgorithm
{
    private const int BitsInLastCell = 32;
    private const byte Shift = 11;
    private const int WidthInBits = 160;

    private ulong[] _data = null!;
    private long _lengthSoFar;
    private int _shiftSoFar;

    public QuickXorHash() => Initialize();

    public override int HashSize => WidthInBits;

    public override void Initialize()
    {
        _data = new ulong[(WidthInBits - 1) / 64 + 1];
        _shiftSoFar = 0;
        _lengthSoFar = 0;
    }

    protected override void HashCore(byte[] array, int ibStart, int cbSize)
    {
        unchecked
        {
            int currentShift = _shiftSoFar;
            int vectorArrayIndex = currentShift / 64;
            int vectorOffset = currentShift % 64;
            int iterations = Math.Min(cbSize, WidthInBits);

            for (int i = 0; i < iterations; i++)
            {
                bool isLastCell = vectorArrayIndex == _data.Length - 1;
                int bitsInVectorCell = isLastCell ? BitsInLastCell : 64;

                if (vectorOffset <= bitsInVectorCell - 8)
                {
                    for (int j = ibStart + i; j < cbSize + ibStart; j += WidthInBits)
                        _data[vectorArrayIndex] ^= (ulong)array[j] << vectorOffset;
                }
                else
                {
                    int index1 = vectorArrayIndex;
                    int index2 = isLastCell ? 0 : vectorArrayIndex + 1;
                    byte low = (byte)(bitsInVectorCell - vectorOffset);
                    byte xored = 0;
                    for (int j = ibStart + i; j < cbSize + ibStart; j += WidthInBits)
                        xored ^= array[j];
                    _data[index1] ^= (ulong)xored << vectorOffset;
                    _data[index2] ^= (ulong)xored >> low;
                }

                vectorOffset += Shift;
                while (vectorOffset >= bitsInVectorCell)
                {
                    vectorArrayIndex = isLastCell ? 0 : vectorArrayIndex + 1;
                    vectorOffset -= bitsInVectorCell;
                    isLastCell = vectorArrayIndex == _data.Length - 1;
                    bitsInVectorCell = isLastCell ? BitsInLastCell : 64;
                }
            }

            _shiftSoFar = (int)((_shiftSoFar + (long)Shift * (cbSize % WidthInBits)) % WidthInBits);
        }
        _lengthSoFar += cbSize;
    }

    protected override byte[] HashFinal()
    {
        var rgb = new byte[(WidthInBits - 1) / 8 + 1];
        for (int i = 0; i < _data.Length - 1; i++)
            Buffer.BlockCopy(BitConverter.GetBytes(_data[i]), 0, rgb, i * 8, 8);
        Buffer.BlockCopy(BitConverter.GetBytes(_data[^1]), 0, rgb, (_data.Length - 1) * 8,
            rgb.Length - (_data.Length - 1) * 8);

        var lengthBytes = BitConverter.GetBytes(_lengthSoFar);
        for (int i = 0; i < lengthBytes.Length; i++)
            rgb[WidthInBits / 8 - lengthBytes.Length + i] ^= lengthBytes[i];
        return rgb;
    }
}

public static class HashUtil
{
    public static HashAlgorithm Create(string type) => type.ToLowerInvariant() switch
    {
        "md5" => MD5.Create(),
        "sha1" => SHA1.Create(),
        "quickxor" => new QuickXorHash(),
        _ => throw new NotSupportedException($"Hash non supportato: {type}"),
    };

    public static string ToHex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    public static string Base64ToHex(string b64) => ToHex(Convert.FromBase64String(b64));

    /// <summary>Calcola l'hash di uno stream in lettura sequenziale, riportando i byte letti.</summary>
    public static async Task<string> ComputeAsync(Stream s, string type, Action<long>? onBytes, CancellationToken ct)
    {
        using var h = Create(type);
        var buf = new byte[1 << 20];
        int n;
        while ((n = await s.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            h.TransformBlock(buf, 0, n, null, 0);
            onBytes?.Invoke(n);
        }
        h.TransformFinalBlock([], 0, 0);
        return ToHex(h.Hash!);
    }
}
