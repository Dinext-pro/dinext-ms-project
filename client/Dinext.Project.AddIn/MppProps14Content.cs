using System.IO;
using System.Text;

namespace Dinext.Project.AddIn
{
    internal static class MppProps14Content
    {
        private const int HeaderSize = 16;
        private const int PropertyHeaderSize = 12;
        private const int UserHeaderSize = 8;
        private const int CurrentUser = 0x3540000B;
        private const int PreviousUser = -1;
        private static readonly Encoding UserNameEncoding = new UnicodeEncoding(false, false, true);

        // Project 2019 appends a user table after the counted root properties when opening an MPP.
        internal static int PayloadLength(byte[] bytes)
        {
            if (bytes.Length < HeaderSize)
                return bytes.Length;
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = new BinaryReader(stream);
            stream.Position = 12;
            var propCount = reader.ReadUInt16();
            stream.Position = HeaderSize;
            for (var index = 0; index < propCount; index++)
            {
                if (stream.Length - stream.Position < PropertyHeaderSize)
                    return bytes.Length;
                var length = reader.ReadInt32();
                var remainingRecord = PropertyHeaderSize - sizeof(int) + (long)length + (length & 1);
                if (length <= 0 || remainingRecord > stream.Length - stream.Position)
                    return bytes.Length;
                stream.Position += remainingRecord;
            }

            var payload = (int)stream.Position;
            if (stream.Length - stream.Position < sizeof(int))
                return bytes.Length;
            var userCount = reader.ReadInt32();
            if (userCount < 1 || userCount > (stream.Length - stream.Position) / (UserHeaderSize + 2))
                return bytes.Length;
            for (var index = 0; index < userCount; index++)
            {
                if (stream.Length - stream.Position < UserHeaderSize)
                    return bytes.Length;
                var entry = reader.ReadInt32();
                var length = reader.ReadInt32();
                var expected = index == userCount - 1 ? CurrentUser : PreviousUser;
                if (entry != expected || length < 2 || (length & 1) != 0 || length > stream.Length - stream.Position)
                    return bytes.Length;
                try { UserNameEncoding.GetCharCount(reader.ReadBytes(length)); }
                catch (DecoderFallbackException) { return bytes.Length; }
            }
            return stream.Position == stream.Length ? payload : bytes.Length;
        }
    }
}
