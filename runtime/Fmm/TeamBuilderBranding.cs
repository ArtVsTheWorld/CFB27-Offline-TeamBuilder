using System;
using System.IO;
using System.Text;

namespace OfflineTeamBuilderRuntime;

internal static class TeamBuilderBranding
{
    internal const string Revision = "tb-icon-1";

    internal static byte[] ReadIcon()
    {
        using var icon = typeof(TeamBuilderBranding).Assembly.GetManifestResourceStream("TeamBuilderIcon.png")
            ?? throw new InvalidDataException("The TeamBuilder icon is missing.");
        using var bytes = new MemoryStream();
        icon.CopyTo(bytes);
        return bytes.ToArray();
    }

    // The shipped Frosty v9 mods put the icon first. Keep the game resource
    // records and existing payloads intact while adding the new icon.
    internal static void ApplyToFrosty(string input, string output, byte[] icon)
    {
        using var source = File.OpenRead(input);
        using var reader = new BinaryReader(source, Encoding.UTF8, leaveOpen: true);
        if (reader.ReadUInt64() != 72155812747760198UL || reader.ReadInt32() != 9)
            throw new InvalidDataException("Expected a TeamBuilder Frosty v9 package.");
        long manifest = reader.ReadInt64();
        int payloads = reader.ReadInt32();
        if (payloads < 0 || manifest < 0 || manifest > source.Length - 16L * payloads)
            throw new InvalidDataException("The Frosty payload table is invalid.");
        int profileLength = reader.ReadByte();
        source.Position += profileLength + 24;
        for (int i = 0; i < 3; i++) ReadText(reader);
        long versionStart = source.Position;
        ReadText(reader);
        long versionEnd = source.Position;
        ReadText(reader);
        ReadText(reader);
        if (reader.ReadInt32() <= 0) throw new InvalidDataException("The Frosty package has no resource records.");
        long iconStart = source.Position;
        if (reader.ReadByte() != 0) throw new InvalidDataException("Expected the icon as the first resource.");
        int oldIcon = reader.ReadInt32();
        if (ReadText(reader) != "Icon" || oldIcon < -1 || oldIcon >= payloads)
            throw new InvalidDataException("The Frosty icon record is invalid.");
        if (oldIcon != -1)
        {
            source.Position += 33; // hash, length, flags, handler
            ReadText(reader);
        }
        if (reader.ReadInt32() != 0 || source.Position > manifest)
            throw new InvalidDataException("The Frosty icon unexpectedly has bundle references.");
        long iconEnd = source.Position;
        long tableEnd = manifest + 16L * payloads;
        using var target = new FileStream(output, FileMode.CreateNew, FileAccess.ReadWrite);
        using var writer = new BinaryWriter(target, Encoding.UTF8, leaveOpen: true);
        CopyRange(source, target, 0, versionStart);
        WriteText(writer, PluginIdentity.Version);
        CopyRange(source, target, versionEnd, iconStart);
        writer.Write((byte)0);
        writer.Write(payloads);
        WriteText(writer, "Icon");
        writer.Write(new byte[20]);
        writer.Write((long)icon.Length);
        writer.Write((byte)0);
        writer.Write(0);
        WriteText(writer, string.Empty);
        writer.Write(0);
        CopyRange(source, target, iconEnd, manifest);
        long newManifest = target.Position;
        CopyRange(source, target, manifest, tableEnd);
        writer.Write(source.Length - tableEnd);
        writer.Write((long)icon.Length);
        source.CopyTo(target);
        writer.Write(icon);
        target.Position = 12;
        writer.Write(newManifest);
        writer.Write(checked(payloads + 1));
    }

    private static string ReadText(BinaryReader reader)
    {
        using var bytes = new MemoryStream();
        for (int i = 0; i < 65536; i++)
        {
            byte value = reader.ReadByte();
            if (value == 0) return Encoding.UTF8.GetString(bytes.ToArray());
            bytes.WriteByte(value);
        }
        throw new InvalidDataException("The Frosty header string is too long.");
    }

    private static void WriteText(BinaryWriter writer, string value)
    {
        writer.Write(Encoding.UTF8.GetBytes(value));
        writer.Write((byte)0);
    }

    private static void CopyRange(Stream source, Stream target, long start, long end)
    {
        source.Position = start;
        byte[] buffer = new byte[65536];
        while (source.Position < end)
        {
            int size = (int)Math.Min(buffer.Length, end - source.Position);
            source.ReadExactly(buffer.AsSpan(0, size));
            target.Write(buffer, 0, size);
        }
    }
}
