using System.Security.Cryptography;
using System.Text;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>RFC 4122 version-5 (SHA-1, name-based) UUIDs: the same decision, read again, is the same command id.</summary>
public static class DeterministicId
{
    private static readonly Guid Namespace = Guid.Parse("3f9a6c2e-8b1d-4e7a-9c5f-2d4b6a8e0c13");

    public static string V5(string name)
    {
        var namespaceBytes = Namespace.ToByteArray();
        SwapByteOrder(namespaceBytes);
        var hash = SHA1.HashData(namespaceBytes.Concat(Encoding.UTF8.GetBytes(name)).ToArray());
        var guidBytes = new byte[16];
        Array.Copy(hash, guidBytes, 16);
        guidBytes[6] = (byte)((guidBytes[6] & 0x0F) | 0x50);
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);
        SwapByteOrder(guidBytes);
        return new Guid(guidBytes).ToString();
    }

    // Guid.ToByteArray() is little-endian for the first three fields; RFC byte order is big-endian.
    private static void SwapByteOrder(byte[] guid)
    {
        (guid[0], guid[3]) = (guid[3], guid[0]);
        (guid[1], guid[2]) = (guid[2], guid[1]);
        (guid[4], guid[5]) = (guid[5], guid[4]);
        (guid[6], guid[7]) = (guid[7], guid[6]);
    }
}
