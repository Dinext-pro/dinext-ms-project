using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using IStream = System.Runtime.InteropServices.ComTypes.IStream;
using STATSTG = System.Runtime.InteropServices.ComTypes.STATSTG;

namespace Dinext.Project.AddIn
{
#if NET8_0_OR_GREATER
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
#endif
    internal static partial class MppCheckpointStorage
    {
        internal static string ReadOpenContentDigest(string path) => ReadSharedCopy(path, ReadContentDigest);

        internal static string ReadContentDigest(byte[] contents)
        {
            var copy = Path.Combine(Path.GetTempPath(), $"Dinext-reference-{Guid.NewGuid():N}.mpp");
            var created = false;
            try
            {
                using (var file = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    file.Write(contents, 0, contents.Length);
                }
                return ReadContentDigest(copy);
            }
            finally { if (created) File.Delete(copy); }
        }

        internal static string ReadContentDigest(string path)
        {
            var interfaceId = typeof(IStorage).GUID;
            Marshal.ThrowExceptionForHR(OpenCompoundStorage(path, ReadDenyWrite, CompoundStorage, 0,
                IntPtr.Zero, IntPtr.Zero, ref interfaceId, out var storage));
            var bytesRead = Marshal.AllocCoTaskMem(sizeof(int));
            try
            {
                using var digest = SHA256.Create();
                using var stream = new CryptoStream(Stream.Null, digest, CryptoStreamMode.Write);
                using var writer = new BinaryWriter(stream);
                WriteContent(writer, storage, new byte[64 * 1024], bytesRead, root: true);
                writer.Flush();
                stream.FlushFinalBlock();
                return BitConverter.ToString(digest.Hash ?? throw new CryptographicException("MPP digest is missing."))
                    .Replace("-", "").ToLowerInvariant();
            }
            finally
            {
                Marshal.FreeCoTaskMem(bytesRead);
                Marshal.ReleaseComObject(storage);
            }
        }

        private static void WriteContent(BinaryWriter writer, IStorage storage, byte[] buffer, IntPtr bytesRead, bool root)
        {
            storage.Stat(out var storageInfo, flags: 1);
            writer.Write(storageInfo.clsid.ToByteArray());
            writer.Write(storageInfo.grfStateBits);
            var elements = Elements(storage);
            writer.Write(elements.Count);
            foreach (var entry in elements.OrderBy(element => element.pwcsName, StringComparer.Ordinal))
            {
                writer.Write(entry.type);
                writer.Write(entry.pwcsName);
                switch (entry.type)
                {
                    case 1:
                        storage.OpenStorage(entry.pwcsName, IntPtr.Zero, ReadExclusive, IntPtr.Zero, 0, out var child);
                        try { WriteContent(writer, child, buffer, bytesRead, root: false); }
                        finally { Marshal.ReleaseComObject(child); }
                        break;
                    case 2:
                        storage.OpenStream(entry.pwcsName, IntPtr.Zero, ReadExclusive, 0, out var stream);
                        try
                        {
                            var props = root && entry.pwcsName == "Props14";
                            WriteStream(writer, stream, entry.cbSize, props, buffer, bytesRead);
                        }
                        finally { Marshal.ReleaseComObject(stream); }
                        break;
                    default:
                        throw new InvalidDataException("Неподдерживаемая структура данных в сохранённом MPP.");
                }
            }
        }

        private static List<STATSTG> Elements(IStorage storage)
        {
            storage.EnumElements(0, IntPtr.Zero, 0, out var elements);
            try
            {
                var result = new List<STATSTG>();
                for (;;)
                {
                    var status = elements.Next(1, out var entry, IntPtr.Zero);
                    Marshal.ThrowExceptionForHR(status);
                    if (status != 0)
                        return result;
                    result.Add(entry);
                }
            }
            finally { Marshal.ReleaseComObject(elements); }
        }

        private static void WriteStream(BinaryWriter writer, IStream stream, long size, bool props, byte[] buffer, IntPtr bytesRead)
        {
            if (size < 0)
                throw new InvalidDataException("Некорректная длина потока MPP.");
            if (props && size <= buffer.Length)
            {
                var properties = new byte[(int)size];
                ReadExact(stream, properties, properties.Length, bytesRead);
                var length = MppProps14Content.PayloadLength(properties);
                writer.Write((long)length);
                writer.Write(properties, 0, length);
                return;
            }

            writer.Write(size);
            while (size > 0)
            {
                var length = (int)Math.Min(buffer.Length, size);
                ReadExact(stream, buffer, length, bytesRead);
                writer.Write(buffer, 0, length);
                size -= length;
            }
        }

        private static void ReadExact(IStream stream, byte[] bytes, int length, IntPtr bytesRead)
        {
            if (length == 0)
                return;
            stream.Read(bytes, length, bytesRead);
            if (Marshal.ReadInt32(bytesRead) != length)
                throw new EndOfStreamException("Проектный файл изменился при чтении потока MPP.");
        }

        [DllImport("ole32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "StgOpenStorageEx")]
        private static extern int OpenCompoundStorage(string path, uint mode, uint format, uint attributes,
            IntPtr options, IntPtr reserved, ref Guid interfaceId, out IStorage storage);

        [ComImport, Guid("0000000B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IStorage
        {
            // Unused methods retain their positions in the native IStorage vtable.
            void CreateStream();
            void OpenStream([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr reserved, uint mode, uint unused, out IStream stream);
            void CreateStorage();
            void OpenStorage([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr priority, uint mode, IntPtr exclude,
                uint reserved, out IStorage storage);
            void CopyTo();
            void MoveElementTo();
            void Commit();
            void Revert();
            void EnumElements(uint reserved1, IntPtr reserved2, uint reserved3, out IEnumStatStorage elements);
            void DestroyElement();
            void RenameElement();
            void SetElementTimes();
            void SetClass();
            void SetStateBits();
            void Stat(out STATSTG data, uint flags);
        }

        [ComImport, Guid("0000000D-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IEnumStatStorage
        {
            [PreserveSig]
            int Next(uint count, out STATSTG entry, IntPtr fetched);
        }
    }
}
