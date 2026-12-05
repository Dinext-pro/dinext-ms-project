using System.Text;
using OpenMcdf;

namespace Dinext.Project.DesktopProbe;

internal sealed record MppInput(string Status, string? Format = null);

internal static class MppFileInspector
{
    private const int PasswordFlags = 893386752;
    private const int ReadProtection = 893386756;
    private const int WriteProtection = 893386757;
    private static ReadOnlySpan<byte> CompoundSignature => [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    public static MppInput Inspect(Stream input)
    {
        Span<byte> signature = stackalloc byte[8];
        input.Position = 0;
        var read = input.ReadAtLeast(signature, signature.Length, false);
        if (read != signature.Length || !signature.SequenceEqual(CompoundSignature))
            return new MppInput("wrong_format");

        try
        {
            using var storage = RootStorage.Open(input, StorageModeFlags.LeaveOpen);
            if (!storage.TryOpenStream("\u0001CompObj", out var component))
                return new MppInput("wrong_format");

            string format;
            using (var metadata = new BinaryReader(component))
            {
                metadata.BaseStream.Position = 28;
                var userType = ReadAnsi(metadata, metadata.ReadUInt32());
                format = userType == "Microsoft Project 4.0"
                    ? "MSProject.MPP4"
                    : ReadAnsi(metadata, metadata.ReadUInt32());
            }
            if (!format.StartsWith("MSProject.MPP", StringComparison.OrdinalIgnoreCase))
                return new MppInput("wrong_format", format);
            if (!format.Equals("MSProject.MPP14", StringComparison.OrdinalIgnoreCase) &&
                !format.Equals("MSProject.MPP.14", StringComparison.OrdinalIgnoreCase))
                return new MppInput("unsupported_mpp_format", format);
            if (!storage.TryOpenStream("Props14", out var props))
                return new MppInput("corrupt_mpp", format);

            using var properties = new BinaryReader(props);
            return new MppInput(HasPassword(properties) ? "password_protected" : "candidate", format);
        }
        catch (Exception error) when (error is FileFormatException or EndOfStreamException or InvalidDataException)
        {
            return new MppInput("corrupt_mpp");
        }
    }

    private static string ReadAnsi(BinaryReader reader, uint length)
    {
        // CompObj also permits a numeric clipboard format instead of its ANSI name.
        if (length is 0 or uint.MaxValue or uint.MaxValue - 1)
            return string.Empty;
        if (length > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("Truncated compound-file metadata.");
        // Read the prefix needed to recognize an MPP format without allocating from a file-supplied length.
        Span<byte> bytes = stackalloc byte[64];
        if (length > bytes.Length)
        {
            reader.BaseStream.Seek(length, SeekOrigin.Current);
            return string.Empty;
        }
        reader.BaseStream.ReadExactly(bytes[..(int)length]);
        if (bytes[(int)length - 1] != 0)
            throw new InvalidDataException("Invalid compound-file metadata.");
        return Encoding.ASCII.GetString(bytes[..((int)length - 1)]);
    }

    // Read only the protection indicators from the MPP14 Props stream. The format of
    // these entries is documented by the MPXJ MPP14 reader. Password data is never read.
    private static bool HasPassword(BinaryReader reader)
    {
        var stream = reader.BaseStream;
        stream.Position = 12;
        var count = reader.ReadUInt16();
        stream.Position = 16;
        byte flags = 0;
        var hasReadProtection = false;
        var hasWriteProtection = false;
        for (var index = 0; index < count; index++)
        {
            var length = reader.ReadInt32();
            var key = reader.ReadInt32();
            reader.ReadUInt32();
            var end = stream.Position + length + (length & 1);
            if (length <= 0 || end > stream.Length)
                throw new InvalidDataException("Truncated MPP properties.");
            switch (key)
            {
                case PasswordFlags:
                    flags = reader.ReadByte();
                    break;
                case ReadProtection:
                    hasReadProtection = true;
                    break;
                case WriteProtection:
                    hasWriteProtection = true;
                    break;
            }
            stream.Position = end;
        }
        return ((flags & 1) != 0 && hasReadProtection) || ((flags & 2) != 0 && hasWriteProtection);
    }
}
