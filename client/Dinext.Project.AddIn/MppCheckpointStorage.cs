#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Dinext.Project.AddIn
{
    internal static partial class MppCheckpointStorage
    {
        private static readonly Guid UserDefinedProperties = new Guid("D5CDD505-2E9C-101B-9397-08002B2CF9AE");
        private const uint ReadDenyWrite = 0x20;
        private const uint ReadExclusive = 0x10;
        private const uint CompoundStorage = 0;
        private const int StorageNotFound = unchecked((int)0x80030002);
        private const int ShareViolation = unchecked((int)0x80030020);

        public static string?[] ReadProperties(string path, params string[] names)
        {
            try
            {
                return ReadStorage(path, names);
            }
            catch (COMException error) when (error.HResult == ShareViolation)
            {
                return ReadSharedCopy(path, copy => ReadStorage(copy, names));
            }
        }

        // A private copy lets OLE read the saved file while Project holds its writer handle.
        private static T ReadSharedCopy<T>(string path, Func<string, T> read)
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(path)) ??
                throw new ArgumentException("An MPP file path is required.", nameof(path));
            var copy = Path.Combine(directory, $".dinext-checkpoint-{Guid.NewGuid():N}.tmp");
            var created = false;
            try
            {
                using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var target = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    source.CopyTo(target);
                    if (source.Length != target.Length)
                        throw new IOException("The saved MPP changed while reading its checkpoint.");
                }
                return read(copy);
            }
            finally
            {
                if (created)
                    File.Delete(copy);
            }
        }

        private static string?[] ReadStorage(string path, string[] names)
        {
            var interfaceId = typeof(IPropertySetStorage).GUID;
            Marshal.ThrowExceptionForHR(StgOpenStorageEx(path, ReadDenyWrite, CompoundStorage, 0,
                IntPtr.Zero, IntPtr.Zero, ref interfaceId, out var sets));
            try
            {
                var format = UserDefinedProperties;
                var result = sets.Open(ref format, ReadExclusive, out var properties);
                var values = new string?[names.Length];
                if (result == StorageNotFound)
                    return values;
                Marshal.ThrowExceptionForHR(result);
                try
                {
                    for (var index = 0; index < names.Length; index++)
                        values[index] = Read(properties, names[index]);
                    return values;
                }
                finally
                {
                    Marshal.ReleaseComObject(properties);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(sets);
            }
        }

        private static string? Read(IPropertyStorage properties, string name)
        {
            // PRSPEC_LPWSTR selects the named property directly in the saved compound file.
            var spec = new PropertySpec { Name = Marshal.StringToCoTaskMemUni(name) };
            var value = new PropertyVariant();
            try
            {
                Marshal.ThrowExceptionForHR(properties.ReadMultiple(1, ref spec, ref value));
                switch (value.Type)
                {
                    case 0:
                        return null;
                    case 8:
                        return Marshal.PtrToStringBSTR(value.Pointer);
                    case 30:
                        return Marshal.PtrToStringAnsi(value.Pointer);
                    case 31:
                        return Marshal.PtrToStringUni(value.Pointer);
                    default:
                        throw new InvalidOperationException("The saved MPP contains a checkpoint with an unexpected property type.");
                }
            }
            finally
            {
                PropVariantClear(ref value);
                Marshal.FreeCoTaskMem(spec.Name);
            }
        }

        [DllImport("ole32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int StgOpenStorageEx(string path, uint mode, uint format, uint attributes,
            IntPtr options, IntPtr reserved, ref Guid interfaceId, out IPropertySetStorage storage);

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int PropVariantClear(ref PropertyVariant value);

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertySpec
        {
            public uint Kind;
            public IntPtr Name;
        }

        // Read one value at a time. Storage for the native union is sufficient on both
        // supported Windows architectures, including a pointer-bearing variant.
        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PropertyVariant
        {
            [FieldOffset(0)] public ushort Type;
            [FieldOffset(8)] public IntPtr Pointer;
        }

        [ComImport, Guid("0000013A-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertySetStorage
        {
            [PreserveSig]
            int Create(ref Guid format, IntPtr classId, uint flags, uint mode, out IPropertyStorage storage);

            [PreserveSig]
            int Open(ref Guid format, uint mode, out IPropertyStorage storage);
        }

        [ComImport, Guid("00000138-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStorage
        {
            [PreserveSig]
            int ReadMultiple(uint count, ref PropertySpec spec, ref PropertyVariant value);
        }
    }
}
