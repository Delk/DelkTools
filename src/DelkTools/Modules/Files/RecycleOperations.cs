using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DelkTools.Modules.Files;

internal static class RecycleOperations
{
    private const uint FofSilent = 0x0004;
    private const uint FofAllowUndo = 0x0040;
    private const uint FofNoErrorUi = 0x0400;
    private const uint FofxRecycleOnDelete = 0x00080000;
    private const uint FofxEarlyFailure = 0x00100000;
    private const uint FofxAddUndoRecord = 0x20000000;
    private static readonly Guid FileOperationClass = new("3AD05575-8857-4850-9277-11B85BDB8E09");
    private static readonly Guid ShellItemInterface = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");

    public static Task<MoveResult> RecycleAsync(IReadOnlyList<IndexedFile> files, IntPtr owner, CancellationToken cancellation)
    {
        var completion = new TaskCompletionSource<MoveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(Recycle(files, owner, cancellation));
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static MoveResult Recycle(IReadOnlyList<IndexedFile> files, IntPtr owner, CancellationToken cancellation)
    {
        var checkedDrives = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<ScanIssue>();
        var succeeded = 0;
        var failed = 0;
        foreach (var file in files)
        {
            if (cancellation.IsCancellationRequested)
                break;

            try
            {
                FileSafety.VerifySnapshot(file);
                var root = Path.GetPathRoot(file.Path) ?? throw new IOException("无法识别文件所在分区。");
                if (!checkedDrives.TryGetValue(root, out var supported))
                {
                    var drive = new DriveInfo(root);
                    var query = new RecycleBinInfo { Size = Marshal.SizeOf<RecycleBinInfo>() };
                    supported = drive.DriveType == DriveType.Fixed && SHQueryRecycleBin(root, ref query) >= 0;
                    checkedDrives[root] = supported;
                }
                if (!supported || file.Path.Split(Path.DirectorySeparatorChar).Contains("$Recycle.Bin", StringComparer.OrdinalIgnoreCase))
                    throw new IOException("该位置无法安全移至回收站，已跳过。");

                RecycleOne(file.Path, owner);
                succeeded++;
            }
            catch (Exception error) when (FileSafety.IsFileError(error) || error is COMException or Win32Exception)
            {
                failed++;
                if (errors.Count < 100)
                    errors.Add(new ScanIssue(file.Path, FileUi.ErrorText(error)));
            }
        }

        return new MoveResult(succeeded, failed, null, errors);
    }

    private static void RecycleOne(string path, IntPtr owner)
    {
        var type = Type.GetTypeFromCLSID(FileOperationClass, throwOnError: true)!;
        var operation = (IFileOperation)Activator.CreateInstance(type)!;
        try
        {
            var shellItemId = ShellItemInterface;
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, IntPtr.Zero, ref shellItemId, out var item));
            try
            {
                operation.SetOperationFlags(FofSilent | FofAllowUndo | FofNoErrorUi
                    | FofxRecycleOnDelete | FofxEarlyFailure | FofxAddUndoRecord);
                if (owner != IntPtr.Zero)
                    operation.SetOwnerWindow(owner);
                operation.DeleteItem(item, IntPtr.Zero);
                operation.PerformOperations();
                operation.GetAnyOperationsAborted(out var aborted);
                if (aborted || File.Exists(path))
                    throw new IOException("Windows 未将此文件移至回收站。");
            }
            finally
            {
                Marshal.ReleaseComObject(item);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(operation);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RecycleBinInfo
    {
        public int Size;
        public long Bytes, Items;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string root, ref RecycleBinInfo info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    [ComImport]
    [Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem { }

    [ComImport]
    [Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise();
        void Unadvise();
        void SetOperationFlags(uint flags);
        void SetProgressMessage();
        void SetProgressDialog();
        void SetProperties();
        void SetOwnerWindow(IntPtr owner);
        void ApplyPropertiesToItem();
        void ApplyPropertiesToItems();
        void RenameItem();
        void RenameItems();
        void MoveItem();
        void MoveItems();
        void CopyItem();
        void CopyItems();
        void DeleteItem([MarshalAs(UnmanagedType.Interface)] IShellItem item, IntPtr progressSink);
        void DeleteItems();
        void NewItem();
        void PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}
