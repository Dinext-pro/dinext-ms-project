using System.Text;
using Dinext.Project.AddIn;
using Xunit;

namespace Dinext.Project.Tests;

public sealed class MppProps14ContentTests
{
    [Fact]
    public void OpeningTheFileMayAddUserRecordsWithoutChangingItsProperties()
    {
        var before = Properties(42);
        var opened = AppendUsers(before, "First operator");
        var reopened = AppendUsers(before, "First operator", "Second operator");

        Assert.Equal(before, opened[..MppProps14Content.PayloadLength(opened)]);
        Assert.Equal(before, reopened[..MppProps14Content.PayloadLength(reopened)]);
        var changed = AppendUsers(Properties(43), "First operator", "Second operator");
        Assert.NotEqual(before, changed[..MppProps14Content.PayloadLength(changed)]);
    }

    [Fact]
    public void UnknownOrIncompleteTrailingRecordsRemainInTheContent()
    {
        var properties = Properties(42);
        var appended = AppendUsers(properties, "Operator");
        var truncated = appended[..^1];
        Assert.Equal(truncated.Length, MppProps14Content.PayloadLength(truncated));

        appended[properties.Length + 4] = 0x0C;
        Assert.Equal(appended.Length, MppProps14Content.PayloadLength(appended));
    }

    private static byte[] Properties(int value)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(new byte[12]);
        writer.Write((ushort)1);
        writer.Write((ushort)0);
        writer.Write(4);
        writer.Write(0x02400002);
        writer.Write(4);
        writer.Write(value);
        return stream.ToArray();
    }

    private static byte[] AppendUsers(byte[] properties, params string[] names)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(properties);
        writer.Write(names.Length);
        for (var index = 0; index < names.Length; index++)
        {
            var text = Encoding.Unicode.GetBytes(names[index]);
            writer.Write(index == names.Length - 1 ? 0x3540000B : -1);
            writer.Write(text.Length);
            writer.Write(text);
        }
        return stream.ToArray();
    }
}
