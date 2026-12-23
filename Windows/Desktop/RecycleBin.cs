using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace AgentRoom
{
    internal static class RecycleBin
    {
        [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileOperation
        {
            // Unused slots preserve the IFileOperation vtable order.
            void Advise();
            void Unadvise();
            void SetOperationFlags(uint flags);
            void SetProgressMessage();
            void SetProgressDialog();
            void SetProperties();
            void SetOwnerWindow();
            void ApplyPropertiesToItem();
            void ApplyPropertiesToItems();
            void RenameItem();
            void RenameItems();
            void MoveItem();
            void MoveItems();
            void CopyItem();
            void CopyItems();
            void DeleteItem([MarshalAs(UnmanagedType.Interface)] IShellItem item, IProgressSink sink);
            void DeleteItems();
            void NewItem();
            void PerformOperations();
            void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem {}

        [ComVisible(true), Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IProgressSink
        {
            void StartOperations();
            void FinishOperations(int hr);
            void PreRenameItem(uint flags, IntPtr item, IntPtr name);
            void PostRenameItem(uint flags, IntPtr item, IntPtr name, int hr, IntPtr added);
            void PreMoveItem(uint flags, IntPtr item, IntPtr target, IntPtr name);
            void PostMoveItem(uint flags, IntPtr item, IntPtr target, IntPtr name, int hr, IntPtr added);
            void PreCopyItem(uint flags, IntPtr item, IntPtr target, IntPtr name);
            void PostCopyItem(uint flags, IntPtr item, IntPtr target, IntPtr name, int hr, IntPtr added);
            [PreserveSig] int PreDeleteItem(uint flags, IntPtr item);
            void PostDeleteItem(uint flags, IntPtr item, int hr, IntPtr added);
            void PreNewItem(uint flags, IntPtr folder, IntPtr name);
            void PostNewItem(uint flags, IntPtr folder, IntPtr name, IntPtr template, uint attrs, int hr, IntPtr added);
            void UpdateProgress(uint total, uint work);
            void ResetTimer();
            void PauseTimer();
            void ResumeTimer();
        }

        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        sealed class RecycleOnly : IProgressSink
        {
            // Refuse a second attempt as a permanent deletion (for example a full bin).
            public int PreDeleteItem(uint flags, IntPtr item)
            {
                const uint RecycleIfPossible = 0x80;
                return (flags & RecycleIfPossible) != 0 ? 0 : unchecked((int)0x80004004);
            }
            public void StartOperations() {}
            public void FinishOperations(int hr) {}
            public void PreRenameItem(uint flags, IntPtr item, IntPtr name) {}
            public void PostRenameItem(uint flags, IntPtr item, IntPtr name, int hr, IntPtr added) {}
            public void PreMoveItem(uint flags, IntPtr item, IntPtr target, IntPtr name) {}
            public void PostMoveItem(uint flags, IntPtr item, IntPtr target, IntPtr name, int hr, IntPtr added) {}
            public void PreCopyItem(uint flags, IntPtr item, IntPtr target, IntPtr name) {}
            public void PostCopyItem(uint flags, IntPtr item, IntPtr target, IntPtr name, int hr, IntPtr added) {}
            public void PostDeleteItem(uint flags, IntPtr item, int hr, IntPtr added) {}
            public void PreNewItem(uint flags, IntPtr folder, IntPtr name) {}
            public void PostNewItem(uint flags, IntPtr folder, IntPtr name, IntPtr template, uint attrs, int hr, IntPtr added) {}
            public void UpdateProgress(uint total, uint work) {}
            public void ResetTimer() {}
            public void PauseTimer() {}
            public void ResumeTimer() {}
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
        static extern void SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid, out IShellItem item);

        public static void Move(string path)
        {
            Exception error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    Paths.Validate(path, Paths.Same(path, Paths.Main));
                    if (!Catalog.Load(path).Ready) throw new IOException("没有可移除的房间数据。");
                    var drive = new DriveInfo(Path.GetPathRoot(path));
                    if (drive.DriveType != DriveType.Fixed) throw new IOException("请在资源管理器中处理非固定磁盘上的房间。");
                    Guid iid = typeof(IShellItem).GUID;
                    IShellItem item;
                    SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out item);
                    var type = Type.GetTypeFromCLSID(new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"));
                    var shell = (IFileOperation)Activator.CreateInstance(type);
                    try
                    {
                        const uint RecycleOnDelete = 0x80000, AddUndoRecord = 0x20000000;
                        const uint Silent = 4, NoConfirmation = 0x10, NoErrorUI = 0x400, EarlyFailure = 0x100000;
                        shell.SetOperationFlags(RecycleOnDelete | AddUndoRecord | Silent | NoConfirmation | NoErrorUI | EarlyFailure);
                        shell.DeleteItem(item, new RecycleOnly());
                        shell.PerformOperations();
                        bool aborted;
                        shell.GetAnyOperationsAborted(out aborted);
                        if (aborted || Directory.Exists(path)) throw new IOException("无法移到回收站，已取消操作。");
                    }
                    finally { Marshal.FinalReleaseComObject(shell); Marshal.FinalReleaseComObject(item); }
                }
                catch (Exception ex) { error = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (error != null) throw new IOException("移动到回收站失败。" + error.Message, error);
        }
    }
}
