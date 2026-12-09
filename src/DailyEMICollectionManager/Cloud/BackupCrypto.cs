using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DailyEMICollectionManager;

/// <summary>The backup could not be decrypted: wrong recovery key, damaged file, or not an encrypted backup.</summary>
internal sealed class BackupDecryptionException(string message) : IOException(message);

/// <summary>
/// AES-256-GCM file encryption for online backups.
/// Layout: "DEMIBK01" | key id (8) | nonce prefix (4) | chunk size (4) | chunks.
/// Each chunk is: plaintext length (4) | ciphertext | tag (16). The nonce is prefix + chunk index, and the
/// header plus a "last chunk" flag are authenticated, so reordering or truncating chunks is detected.
/// </summary>
internal static class BackupCrypto
{
    internal const string NotBackup = "This file is not an encrypted backup.";
    internal const string WrongKey = "This recovery key does not match this backup.";
    internal const string Damaged = "The backup file is damaged or incomplete.";
    internal const string InvalidKey = "Enter the 52-character recovery key exactly as it was shown.";

    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("DEMIBK01");
    private const int KeySize = 32, KeyIdSize = 8, PrefixSize = 4, TagSize = 16, ChunkSize = 1 << 20;
    private const int HeaderSize = 8 + KeyIdSize + PrefixSize + 4;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(KeySize);

    public static byte[] KeyId(byte[] key) =>
        SHA256.HashData(Encoding.ASCII.GetBytes("demi-key-id").Concat(key).ToArray())[..KeyIdSize];

    public static string KeyIdText(byte[] key) => Convert.ToHexString(KeyId(key)).ToLowerInvariant();

    /// <summary>Shows a key as 13 groups of 4 letters and digits, for example ABCD-EFGH-…</summary>
    public static string FormatKey(byte[] key)
    {
        var characters = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var value in key)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                characters.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
                buffer &= (1 << bits) - 1;
            }
        }
        if (bits > 0) characters.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        var text = characters.ToString();
        return string.Join('-', Enumerable.Range(0, (text.Length + 3) / 4).Select(i => text.Substring(i * 4, Math.Min(4, text.Length - i * 4))));
    }

    public static bool TryParseKey(string? text, out byte[] key)
    {
        key = [];
        if (text is null) return false;
        var clean = new string(text.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()).ToUpperInvariant();
        if (clean.Length != 52) return false;
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var character in clean)
        {
            int value = Alphabet.IndexOf(character);
            if (value < 0) return false;
            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                bytes.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
                buffer &= (1 << bits) - 1;
            }
        }
        if (bytes.Count != KeySize || buffer != 0) return false;
        key = bytes.ToArray();
        return true;
    }

    public static byte[] ReadKeyId(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ReadHeader(input)[8..(8 + KeyIdSize)];
    }

    public static void Encrypt(string source, string destination, byte[] key)
    {
        if (key.Length != KeySize) throw new ArgumentException("A 256-bit key is required.", nameof(key));
        var header = new byte[HeaderSize];
        Magic.CopyTo(header, 0);
        KeyId(key).CopyTo(header, 8);
        RandomNumberGenerator.Fill(header.AsSpan(8 + KeyIdSize, PrefixSize));
        BitConverter.TryWriteBytes(header.AsSpan(8 + KeyIdSize + PrefixSize), ChunkSize);
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(header);
        using var aes = new AesGcm(key, TagSize);
        var current = new byte[ChunkSize];
        var following = new byte[ChunkSize];
        int count = ReadFull(input, current);
        for (long index = 0; ; index++)
        {
            int ahead = count < ChunkSize ? 0 : ReadFull(input, following);
            bool last = ahead == 0;
            var cipher = new byte[count];
            var tag = new byte[TagSize];
            aes.Encrypt(Nonce(header, index), current.AsSpan(0, count), cipher, tag, Aad(header, last));
            output.Write(BitConverter.GetBytes(count));
            output.Write(cipher);
            output.Write(tag);
            if (last) break;
            (current, following) = (following, current);
            count = ahead;
        }
        output.Flush(true);
    }

    /// <summary>Decrypts to a new file. A wrong key or damaged file throws and leaves no output file behind.</summary>
    public static void Decrypt(string source, string destination, byte[] key)
    {
        try
        {
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            Process(source, key, output);
            output.Flush(true);
        }
        catch
        {
            File.Delete(destination);
            throw;
        }
    }

    /// <summary>Checks every chunk's authentication tag without writing the plaintext anywhere.</summary>
    public static void Verify(string source, byte[] key) => Process(source, key, Stream.Null);

    private static void Process(string source, byte[] key, Stream sink)
    {
        if (key.Length != KeySize) throw new BackupDecryptionException(InvalidKey);
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        var header = ReadHeader(input);
        if (!CryptographicOperations.FixedTimeEquals(header.AsSpan(8, KeyIdSize), KeyId(key)))
            throw new BackupDecryptionException(WrongKey);
        if (BitConverter.ToInt32(header, 8 + KeyIdSize + PrefixSize) != ChunkSize) throw new BackupDecryptionException(NotBackup);
        using var aes = new AesGcm(key, TagSize);
        var lengthBytes = new byte[4];
        for (long index = 0; ; index++)
        {
            if (ReadFull(input, lengthBytes) != 4) throw new BackupDecryptionException(Damaged);
            int count = BitConverter.ToInt32(lengthBytes);
            if (count < 0 || count > ChunkSize) throw new BackupDecryptionException(Damaged);
            var cipher = new byte[count];
            var tag = new byte[TagSize];
            if (ReadFull(input, cipher) != count || ReadFull(input, tag) != TagSize) throw new BackupDecryptionException(Damaged);
            bool last = input.Position == input.Length;
            var plain = new byte[count];
            try { aes.Decrypt(Nonce(header, index), cipher, tag, plain, Aad(header, last)); }
            catch (CryptographicException) { throw new BackupDecryptionException(Damaged); }
            sink.Write(plain);
            if (last) return;
        }
    }

    private static byte[] ReadHeader(Stream input)
    {
        var header = new byte[HeaderSize];
        if (ReadFull(input, header) != HeaderSize || !header.AsSpan(0, 8).SequenceEqual(Magic))
            throw new BackupDecryptionException(NotBackup);
        return header;
    }

    private static int ReadFull(Stream input, byte[] buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = input.Read(buffer, total, buffer.Length - total);
            if (read == 0) break;
            total += read;
        }
        return total;
    }

    private static byte[] Nonce(byte[] header, long index)
    {
        var nonce = new byte[12];
        Array.Copy(header, 8 + KeyIdSize, nonce, 0, PrefixSize);
        BitConverter.TryWriteBytes(nonce.AsSpan(PrefixSize), index);
        return nonce;
    }

    private static byte[] Aad(byte[] header, bool last) => header.Append((byte)(last ? 1 : 0)).ToArray();
}
