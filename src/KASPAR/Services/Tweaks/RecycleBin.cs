using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace KASPAR.Services.Tweaks;

/// <summary>Moves files to the Recycle Bin, and never deletes one for good where there is no Recycle Bin.</summary>
internal static partial class RecycleBin
{
    /// <summary>Throws if the file is still there afterwards, for example on a USB stick, which has no Recycle Bin.</summary>
    public static void Move(string file)
    {
        Exception? error = null;
        // The shell wants a thread like the one of a window, and the command line and Task.Run have none.
        var thread = new Thread(() =>
        {
            try
            {
                MoveHere(file);
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
        {
            throw new IOException(error.Message, error);
        }
    }

    // ─── Windows ────────────────────────────────────────────────────────────

    private static readonly Guid FileOperationClsid = new("3AD05575-8857-4850-9277-11B85BDB8E09");
    private static readonly Guid ShellItemId = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");

    private static void MoveHere(string file)
    {
        const uint inProcess = 1; // CLSCTX_INPROC_SERVER
        const uint silent = 0x0614; // FOF_SILENT | FOF_NOCONFIRMATION | FOF_NOCONFIRMMKDIR | FOF_NOERRORUI
        const uint recycleOnDelete = 0x0008_0000, addUndoRecord = 0x2000_0000;

        // .NET has already prepared COM for this thread.
        Marshal.ThrowExceptionForHR(CoCreateInstance(FileOperationClsid, 0, inProcess, typeof(IFileOperation).GUID, out var pointer));
        IFileOperation operation;
        try
        {
            operation = (IFileOperation)new StrategyBasedComWrappers().GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.None);
        }
        finally
        {
            Marshal.Release(pointer);
        }

        operation.SetOperationFlags(silent | recycleOnDelete | addUndoRecord);
        Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(file, 0, ShellItemId, out var item));
        var guard = new OnlyRecycle();
        try
        {
            operation.DeleteItem(item, guard);
            var result = operation.PerformOperations();
            if (guard.Refused)
            {
                throw new IOException("There is no Recycle Bin for it, for example on a USB stick, so it was left.");
            }
            Marshal.ThrowExceptionForHR(guard.Result);
            Marshal.ThrowExceptionForHR(result);
        }
        finally
        {
            Marshal.Release(item);
        }
        if (File.Exists(file))
        {
            throw new IOException("Windows did not move it.");
        }
    }

    /// <summary>Windows deletes for good what does not fit in the Recycle Bin, unless somebody says no right before.</summary>
    [GeneratedComClass]
    internal sealed partial class OnlyRecycle : IFileOperationProgressSink
    {
        private const int Ok = 0, Abort = unchecked((int)0x8000_4004); // S_OK, E_ABORT

        public bool Refused { get; private set; }

        /// <summary>What became of the file. PerformOperations alone also succeeds if a file was skipped.</summary>
        public int Result { get; private set; }

        public int PreDeleteItem(uint flags, nint item)
        {
            const uint goesToRecycleBin = 0x80; // TSF_DELETE_RECYCLE_IF_POSSIBLE
            Refused = (flags & goesToRecycleBin) == 0;
            return Refused ? Abort : Ok;
        }

        public int PostDeleteItem(uint flags, nint item, int result, nint inRecycleBin)
        {
            Result = result;
            return Ok;
        }

        public int StartOperations() => Ok;
        public int FinishOperations(int result) => Ok;
        public int PreRenameItem(uint flags, nint item, nint newName) => Ok;
        public int PostRenameItem(uint flags, nint item, nint newName, int result, nint newItem) => Ok;
        public int PreMoveItem(uint flags, nint item, nint folder, nint newName) => Ok;
        public int PostMoveItem(uint flags, nint item, nint folder, nint newName, int result, nint newItem) => Ok;
        public int PreCopyItem(uint flags, nint item, nint folder, nint newName) => Ok;
        public int PostCopyItem(uint flags, nint item, nint folder, nint newName, int result, nint newItem) => Ok;
        public int PreNewItem(uint flags, nint folder, nint newName) => Ok;
        public int PostNewItem(uint flags, nint folder, nint newName, nint template, uint attributes, int result, nint newItem) => Ok;
        public int UpdateProgress(uint total, uint soFar) => Ok;
        public int ResetTimer() => Ok;
        public int PauseTimer() => Ok;
        public int ResumeTimer() => Ok;
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint result);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHCreateItemFromParsingName(string path, nint context, in Guid iid, out nint item);

    // Every method must be present, in the order of shobjidl_core.h. Those that are not used have simple types.

    [GeneratedComInterface]
    [Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8")]
    internal partial interface IFileOperation
    {
        void Advise(nint sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage(nint message);
        void SetProgressDialog(nint dialog);
        void SetProperties(nint properties);
        void SetOwnerWindow(nint window);
        void ApplyPropertiesToItem(nint item);
        void ApplyPropertiesToItems(nint items);
        void RenameItem(nint item, nint newName, nint sink);
        void RenameItems(nint items, nint newName);
        void MoveItem(nint item, nint folder, nint newName, nint sink);
        void MoveItems(nint items, nint folder);
        void CopyItem(nint item, nint folder, nint newName, nint sink);
        void CopyItems(nint items, nint folder);
        void DeleteItem(nint item, IFileOperationProgressSink sink);
        void DeleteItems(nint items);
        void NewItem(nint folder, uint attributes, nint name, nint template, nint sink);
        [PreserveSig] int PerformOperations();
        void GetAnyOperationsAborted(out int aborted);
    }

    [GeneratedComInterface]
    [Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2")]
    internal partial interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint flags, nint item, nint newName);
        [PreserveSig] int PostRenameItem(uint flags, nint item, nint newName, int result, nint newItem);
        [PreserveSig] int PreMoveItem(uint flags, nint item, nint folder, nint newName);
        [PreserveSig] int PostMoveItem(uint flags, nint item, nint folder, nint newName, int result, nint newItem);
        [PreserveSig] int PreCopyItem(uint flags, nint item, nint folder, nint newName);
        [PreserveSig] int PostCopyItem(uint flags, nint item, nint folder, nint newName, int result, nint newItem);
        [PreserveSig] int PreDeleteItem(uint flags, nint item);
        [PreserveSig] int PostDeleteItem(uint flags, nint item, int result, nint inRecycleBin);
        [PreserveSig] int PreNewItem(uint flags, nint folder, nint newName);
        [PreserveSig] int PostNewItem(uint flags, nint folder, nint newName, nint template, uint attributes, int result, nint newItem);
        [PreserveSig] int UpdateProgress(uint total, uint soFar);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }
}
