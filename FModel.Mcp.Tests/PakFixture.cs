using System.Security.Cryptography;
using System.Text;

namespace FModel.Mcp.Tests;

internal static class PakFixture
{
    // Small independently written PAK v7 fixture: uncompressed payload, AES-ECB encrypted index.
    public static void WriteEncryptedIndex(
        string path,
        byte[] key,
        string relativePath = "Config/Test.ini",
        Guid? keyGuid = null,
        string mountPoint = "../../../SyntheticGame/",
        string content = "[Fixture]\nValue=42\n")
    {
        var payload = Encoding.UTF8.GetBytes(content);
        using var output = new BinaryWriter(File.Create(path));
        WriteEntry(output, payload);
        output.Write(payload);
        var indexOffset = output.BaseStream.Position;
        using var indexStream = new MemoryStream();
        using (var index = new BinaryWriter(indexStream, Encoding.UTF8, true))
        {
            WriteString(index, mountPoint); index.Write(1);
            WriteString(index, relativePath); WriteEntry(index, payload);
        }
        var plainIndex = indexStream.ToArray();
        var padded = new byte[(plainIndex.Length + 15) / 16 * 16]; plainIndex.CopyTo(padded, 0);
        using var aes = Aes.Create(); aes.Key = key;
        var encrypted = aes.EncryptEcb(padded, PaddingMode.None);
        output.Write(encrypted);
        output.Write((keyGuid ?? Guid.Empty).ToByteArray());
        output.Write((byte)1); // encrypted index
        output.Write(0x5A6F12E1u); output.Write(7);
        output.Write(indexOffset); output.Write((long)encrypted.Length); output.Write(SHA1.HashData(plainIndex));
    }

    // Plaintext index, AES-ECB encrypted file content (PakFile_Version_EncryptionKeyGuid = 7).
    public static void WritePlainIndexEncryptedPayload(
        string path,
        byte[] key,
        string content = "[Fixture]\nSecretValue=99\n",
        string relativePath = "Config/Test.ini",
        Guid? keyGuid = null,
        string mountPoint = "../../../SyntheticGame/") =>
        WritePlainIndexEncryptedEntries(
            path,
            key,
            [(relativePath, Encoding.UTF8.GetBytes(content))],
            keyGuid,
            mountPoint);

    public static void WritePlainIndexEncryptedEntries(
        string path,
        byte[] key,
        IReadOnlyList<(string RelativePath, byte[] Payload)> entries,
        Guid? keyGuid = null,
        string mountPoint = "../../../SyntheticGame/")
    {
        using var aes = Aes.Create();
        aes.Key = key;
        var metadata = new List<(string RelativePath, byte[] Payload, long Offset, long EncryptedSize)>(entries.Count);
        using var output = new BinaryWriter(File.Create(path));
        foreach (var (rel, payload) in entries)
        {
            var padded = new byte[(payload.Length + 15) / 16 * 16];
            payload.CopyTo(padded, 0);
            var encryptedPayload = aes.EncryptEcb(padded, PaddingMode.None);
            var offset = output.BaseStream.Position;
            WriteEntry(output, payload, encrypted: true, encryptedSize: encryptedPayload.Length);
            output.Write(encryptedPayload);
            metadata.Add((rel, payload, offset, encryptedPayload.Length));
        }

        var indexOffset = output.BaseStream.Position;
        using var indexStream = new MemoryStream();
        using (var index = new BinaryWriter(indexStream, Encoding.UTF8, true))
        {
            WriteString(index, mountPoint);
            index.Write(metadata.Count);
            foreach (var item in metadata)
            {
                WriteString(index, item.RelativePath);
                WriteEntry(index, item.Payload, encrypted: true, encryptedSize: item.EncryptedSize, offset: item.Offset);
            }
        }
        var plainIndex = indexStream.ToArray();
        output.Write(plainIndex);
        output.Write((keyGuid ?? Guid.Empty).ToByteArray());
        output.Write((byte)0); // plaintext index
        output.Write(0x5A6F12E1u); output.Write(7);
        output.Write(indexOffset); output.Write((long)plainIndex.Length); output.Write(SHA1.HashData(plainIndex));
    }

    // Minimal Arena Breakout Infinite / Mobile encrypted-index PAK headers for custom-delegate self-contained key classification tests.
    public static void WriteAbiInfiniteEncryptedIndex(string path, Guid? keyGuid = null)
    {
        using var output = new BinaryWriter(File.Create(path));
        output.Write(new byte[32]); // placeholder encrypted index bytes
        output.Write((keyGuid ?? Guid.Empty).ToByteArray());
        output.Write(7); // EPakFileVersion.PakFile_Version_EncryptionKeyGuid
        output.Write(0x53647586u); // PAK_FILE_MAGIC_ArenaBreakoutInfinite
        output.Write((byte)1); // EncryptedIndex = true
        output.Write(new byte[20]); // IndexHash
        output.Write(0UL); // IndexOffset
        output.Write(16UL); // IndexSize
    }

    public static void WriteAbiMobileEncryptedIndex(string path)
    {
        using var output = new BinaryWriter(File.Create(path));
        output.Write(new byte[32]); // placeholder encrypted index bytes
        output.Write(0x53647586u); // PAK_FILE_MAGIC_ArenaBreakoutInfinite accepted by GAME_ArenaBreakoutMobile
        output.Write((byte)1); // EncryptedIndex = true
        output.Write(16L); // IndexSize
        output.Write(0L); // IndexOffset
        output.Write(new byte[20]); // IndexHash
        output.Write(7); // EPakFileVersion.PakFile_Version_EncryptionKeyGuid
        output.Write(new byte[160]); // 5 * 32-byte compression method slots -> SizeArenaBreakoutMobile = 205
    }

    private static void WriteEntry(BinaryWriter writer, byte[] payload, bool encrypted = false, long? encryptedSize = null, long offset = 0L)
    {
        writer.Write(offset); writer.Write(encryptedSize ?? (long)payload.Length); writer.Write((long)payload.Length);
        writer.Write(0); writer.Write(SHA1.HashData(payload)); writer.Write((byte)(encrypted ? 1 : 0)); writer.Write(0u);
    }
    private static void WriteString(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value); writer.Write(bytes.Length + 1); writer.Write(bytes); writer.Write((byte)0);
    }
}
