using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace MergeTxt
{
    // Windows' native folder picker supports a path bar, search and network drives.
    internal static class FolderPicker
    {
        [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
        private class FileOpenDialog { }

        [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr owner);
            void SetFileTypes(uint count, IntPtr filters);
            void SetFileTypeIndex(uint index);
            void GetFileTypeIndex(out uint index);
            void Advise(IntPtr events, out uint cookie);
            void Unadvise(uint cookie);
            void SetOptions(uint options);
            void GetOptions(out uint options);
            void SetDefaultFolder(IShellItem item);
            void SetFolder(IShellItem item);
            void GetFolder(out IShellItem item);
            void GetCurrentSelection(out IShellItem item);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetFileName(out IntPtr name);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void GetResult(out IShellItem item);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, out IntPtr result);
            void GetParent(out IShellItem parent);
            void GetDisplayName(uint type, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        }

        public static string Show(Window owner)
        {
            const uint PickFolders = 0x20, ForceFileSystem = 0x40, PathMustExist = 0x800, NoChangeDir = 8;
            const uint FileSystemPath = 0x80058000;
            const int Cancelled = unchecked((int)0x800704c7);
            var dialog = (IFileDialog)new FileOpenDialog();
            IShellItem item = null;
            try
            {
                uint options;
                dialog.GetOptions(out options);
                dialog.SetOptions(options | PickFolders | ForceFileSystem | PathMustExist | NoChangeDir);
                dialog.SetTitle("选择包含 TXT 文件的文件夹");
                dialog.SetOkButtonLabel("选择文件夹");
                int hr = dialog.Show(new WindowInteropHelper(owner).Handle);
                if (hr == Cancelled) return null;
                Marshal.ThrowExceptionForHR(hr);
                dialog.GetResult(out item);
                string path;
                item.GetDisplayName(FileSystemPath, out path);
                return path;
            }
            finally
            {
                if (item != null) Marshal.ReleaseComObject(item);
                Marshal.ReleaseComObject(dialog);
            }
        }
    }
}
