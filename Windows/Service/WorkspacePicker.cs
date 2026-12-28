using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace AgentRoom
{
    // Browsers cannot provide the absolute paths of selected directories.
    // Use the Windows folder picker only on an authenticated user action.
    // No client-supplied filesystem paths are passed to the shell.
    internal static class WorkspacePicker
    {
        static int open;

        public static Map Pick()
        {
            if (!Environment.UserInteractive)
                throw new InvalidOperationException("此房间没有交互桌面，请粘贴本机绝对路径。");
            if (Interlocked.CompareExchange(ref open, 1, 0) != 0)
                throw new InvalidOperationException("文件夹选择窗口已打开，请先完成选择。");
            try
            {
                string[] selected = null;
                string issue = null;
                var worker = new Thread(() => {
                    try { selected = SelectDirectories(); }
                    catch (ArgumentException ex) { issue = ex.Message; }
                    catch (Exception) { /* A typed path is always available. */ }
                }) { IsBackground = true, Name = "Agent Room folder picker" };
                worker.SetApartmentState(ApartmentState.STA);
                worker.Start();
                worker.Join();
                if (issue != null) throw new ArgumentException(issue);
                if (selected == null) throw new InvalidOperationException("无法打开文件夹选择窗口，请粘贴绝对路径。");
                return new Map { { "paths", selected } };
            }
            finally { Interlocked.Exchange(ref open, 0); }
        }

        static string[] SelectDirectories()
        {
            var dialog = (IOpenDialog)Activator.CreateInstance(Type.GetTypeFromCLSID(
                new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")));
            IItems items = null;
            const uint noChangeDir = 0x8, pickFolders = 0x20, fileSystem = 0x40, multi = 0x200,
                pathMustExist = 0x800, noRecent = 0x2000000, fileSystemPath = 0x80058000;
            try
            {
                uint options;
                dialog.GetOptions(out options);
                dialog.SetOptions(options | noChangeDir | pickFolders | fileSystem | multi | pathMustExist | noRecent);
                dialog.SetTitle("选择本机工作目录（按 Ctrl 可多选）");
                dialog.SetOkButtonLabel("添加目录");
                int result = dialog.Show(IntPtr.Zero);
                if (result == unchecked((int)0x800704C7)) return new string[0]; // cancelled
                Marshal.ThrowExceptionForHR(result);
                dialog.GetResults(out items);
                uint count;
                items.GetCount(out count);
                if (count > RoomStore.MaxWorkDirectories)
                    throw new ArgumentException("每组最多选择 " + RoomStore.MaxWorkDirectories + " 个目录。");
                var paths = new List<string>();
                for (uint i = 0; i < count; i++)
                {
                    IItem item;
                    items.GetItemAt(i, out item);
                    try
                    {
                        string path;
                        item.GetDisplayName(fileSystemPath, out path);
                        paths.Add(path);
                    }
                    finally { Marshal.ReleaseComObject(item); }
                }
                return paths.ToArray();
            }
            finally
            {
                if (items != null) Marshal.ReleaseComObject(items);
                Marshal.ReleaseComObject(dialog);
            }
        }

        // Unused slots retain their native order, including inherited methods.
        [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IOpenDialog
        {
            [PreserveSig] int Show(IntPtr parent);
            void SetFileTypes(); void SetFileTypeIndex(); void GetFileTypeIndex(); void Advise(); void Unadvise();
            void SetOptions(uint options);
            void GetOptions(out uint options);
            void SetDefaultFolder(); void SetFolder(); void GetFolder(); void GetCurrentSelection();
            void SetFileName(); void GetFileName();
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void SetFileNameLabel(); void GetResult(); void AddPlace(); void SetDefaultExtension();
            void Close(); void SetClientGuid(); void ClearClientData(); void SetFilter();
            void GetResults(out IItems items);
        }

        [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IItems
        {
            void BindToHandler(); void GetPropertyStore(); void GetPropertyDescriptionList(); void GetAttributes();
            void GetCount(out uint count);
            void GetItemAt(uint index, out IItem item);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IItem
        {
            void BindToHandler(); void GetParent();
            void GetDisplayName(uint format, [MarshalAs(UnmanagedType.LPWStr)] out string path);
        }
    }
}
