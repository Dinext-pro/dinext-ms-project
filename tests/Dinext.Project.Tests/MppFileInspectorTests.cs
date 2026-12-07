using System.Text;
using Dinext.Project.DesktopProbe;
using OpenMcdf;
using Xunit;

namespace Dinext.Project.Tests;

public sealed class MppFileInspectorTests
{
    [Fact]
    public void XmlRenamedToMppHasTheWrongFormat()
    {
        using var xml = new MemoryStream("<Project/>"u8.ToArray());
        Assert.Equal("wrong_format", MppFileInspector.Inspect(xml).Status);
    }

    [Fact]
    public void TruncatedCompoundFileIsCorrupt()
    {
        using var truncated = new MemoryStream(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 });
        Assert.Equal("corrupt_mpp", MppFileInspector.Inspect(truncated).Status);
    }

    [Theory]
    [InlineData("MSProject.MPP12", "unsupported_mpp_format")]
    [InlineData("MSProject.MPT14", "wrong_format")]
    [InlineData("Excel.Sheet.8", "wrong_format")]
    public void UsesTheFormatInCompoundMetadata(string format, string expected)
    {
        using var input = CompoundFile(format);
        Assert.Equal(expected, MppFileInspector.Inspect(input).Status);
    }

    [Theory]
    [InlineData(0, false, "candidate")]
    [InlineData(1, false, "candidate")]
    [InlineData(1, true, "password_protected")]
    [InlineData(2, true, "password_protected")]
    public void RecognizesReadAndWriteProtectionProperties(byte flags, bool protectionPresent, string expected)
    {
        using var input = CompoundFile("MSProject.MPP14", flags, protectionPresent);
        Assert.Equal(expected, MppFileInspector.Inspect(input).Status);
    }

    [Fact]
    public void NativeFormatWithMissingPropertiesIsCorrupt()
    {
        using var input = CompoundFile("MSProject.MPP14");
        Assert.Equal("corrupt_mpp", MppFileInspector.Inspect(input).Status);
    }

    private static MemoryStream CompoundFile(string format, byte? flags = null, bool protectionPresent = false)
    {
        var file = new MemoryStream();
        using var storage = RootStorage.Create(file, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen);
        using (var writer = new BinaryWriter(storage.CreateStream("\u0001CompObj")))
        {
            writer.Write(new byte[28]);
            WriteAnsi(writer, "Microsoft Project 14.0");
            WriteAnsi(writer, format);
            WriteAnsi(writer, "MSProject.Project.9");
        }
        if (flags is not null)
        {
            using var writer = new BinaryWriter(storage.CreateStream("Props14"));
            writer.Write(new byte[12]);
            writer.Write((ushort)(protectionPresent ? 2 : 1));
            writer.Write((ushort)0);
            writer.Write(1);
            writer.Write(893386752);
            writer.Write(0);
            writer.Write(flags.Value);
            writer.Write((byte)0);
            if (protectionPresent)
            {
                writer.Write(2);
                writer.Write(flags == 2 ? 893386757 : 893386756);
                writer.Write(0);
                writer.Write((ushort)1);
            }
        }
        return file;
    }

    private static void WriteAnsi(BinaryWriter writer, string value)
    {
        writer.Write(value.Length + 1);
        writer.Write(Encoding.ASCII.GetBytes(value));
        writer.Write((byte)0);
    }
}
