using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Workbench.UsedBlocks
{
    internal static class NativeFolderDialog
    {
        [DllImport("ole32.dll")]
        private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

        [DllImport("ole32.dll")]
        private static extern void CoUninitialize();

        [DllImport("ole32.dll")]
        private static extern void CoTaskMemFree(IntPtr pv);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SHCreateItemFromParsingName(string pszPath, IntPtr pbc, ref Guid riid, out IntPtr ppv);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        private const uint CoinitApartmentThreaded = 2;
        private const uint FosNoChangeDir = 0x8;
        private const uint FosPickFolders = 0x20;
        private const uint FosForceFileSystem = 0x40;
        private const uint FosAllowMultiSelect = 0x200;
        private const uint SigdnFileSysPath = 0x80058000;

        private static void CheckHr(int hr)
        {
            if (hr < 0) { Marshal.ThrowExceptionForHR(hr); }
        }

        private static int QueryResultsVtable(IntPtr arrayPtr, out List<string> paths)
        {
            paths = new List<string>();
            if (arrayPtr == IntPtr.Zero) { return -2147467261; }
            try
            {
                IntPtr vtable = Marshal.ReadIntPtr(arrayPtr);
                IntPtr getCountPtr = Marshal.ReadIntPtr(vtable, 7 * IntPtr.Size);
                GetCountDelegate getCount = (GetCountDelegate)Marshal.GetDelegateForFunctionPointer(getCountPtr, typeof(GetCountDelegate));
                uint count;
                int hr = getCount(arrayPtr, out count);
                if (hr < 0) { return hr; }
                IntPtr getItemAtPtr = Marshal.ReadIntPtr(vtable, 8 * IntPtr.Size);
                GetItemAtDelegate getItemAt = (GetItemAtDelegate)Marshal.GetDelegateForFunctionPointer(getItemAtPtr, typeof(GetItemAtDelegate));
                for (uint i = 0; i < count; i++)
                {
                    IntPtr item = IntPtr.Zero;
                    hr = getItemAt(arrayPtr, i, out item);
                    if (hr < 0) { return hr; }
                    if (item != IntPtr.Zero)
                    {
                        try
                        {
                            IntPtr itemVtable = Marshal.ReadIntPtr(item);
                            IntPtr getDisplayNamePtr = Marshal.ReadIntPtr(itemVtable, 5 * IntPtr.Size);
                            GetDisplayNameDelegate getDisplayName = (GetDisplayNameDelegate)Marshal.GetDelegateForFunctionPointer(getDisplayNamePtr, typeof(GetDisplayNameDelegate));
                            IntPtr namePtr = IntPtr.Zero;
                            try
                            {
                                hr = getDisplayName(item, SigdnFileSysPath, out namePtr);
                                if (hr < 0) { return hr; }
                                string path = Marshal.PtrToStringUni(namePtr);
                                if (!string.IsNullOrEmpty(path)) { paths.Add(path); }
                            }
                            finally
                            {
                                if (namePtr != IntPtr.Zero) { CoTaskMemFree(namePtr); }
                            }
                        }
                        finally
                        {
                            Marshal.Release(item);
                        }
                    }
                }
                return 0;
            }
            finally
            {
                Marshal.Release(arrayPtr);
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetCountDelegate(IntPtr self, out uint count);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetItemAtDelegate(IntPtr self, uint index, out IntPtr item);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetDisplayNameDelegate(IntPtr self, uint sigdn, out IntPtr name);

        internal static string[] Pick(IntPtr ownerHandle, string initialFolder)
        {
            int initHr = CoInitializeEx(IntPtr.Zero, CoinitApartmentThreaded);
            bool uninit = initHr >= 0;
            IntPtr dialogPtr = IntPtr.Zero;
            IntPtr folderPtr = IntPtr.Zero;
            try
            {
                Guid clsid = new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
                Guid dialogIid = new Guid("d57c7288-d4ad-4768-be02-9d969532d960");
                CheckHr(CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref dialogIid, out dialogPtr));
                IntPtr vtable = Marshal.ReadIntPtr(dialogPtr);
                SetOptionsDelegate setOptions = (SetOptionsDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 9 * IntPtr.Size), typeof(SetOptionsDelegate));
                GetOptionsDelegate getOptions = (GetOptionsDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 10 * IntPtr.Size), typeof(GetOptionsDelegate));
                SetFolderDelegate setFolder = (SetFolderDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 12 * IntPtr.Size), typeof(SetFolderDelegate));
                SetTitleDelegate setTitle = (SetTitleDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 17 * IntPtr.Size), typeof(SetTitleDelegate));
                ShowDelegate show = (ShowDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size), typeof(ShowDelegate));
                GetResultsDelegate getResults = (GetResultsDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 27 * IntPtr.Size), typeof(GetResultsDelegate));

                uint options;
                CheckHr(getOptions(dialogPtr, out options));
                CheckHr(setOptions(dialogPtr, options | FosNoChangeDir | FosPickFolders | FosForceFileSystem | FosAllowMultiSelect));
                CheckHr(setTitle(dialogPtr, "选择测试数据目录（可多选）"));

                if (!string.IsNullOrEmpty(initialFolder) && System.IO.Directory.Exists(initialFolder))
                {
                    Guid itemIid = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe");
                    int shr = SHCreateItemFromParsingName(initialFolder, IntPtr.Zero, ref itemIid, out folderPtr);
                    if (shr >= 0 && folderPtr != IntPtr.Zero) { setFolder(dialogPtr, folderPtr); }
                }

                IntPtr owner = ownerHandle != IntPtr.Zero ? ownerHandle : GetForegroundWindow();
                int status = show(dialogPtr, owner);
                if (unchecked((uint)status) == 0x800704C7u) { return new string[0]; }
                CheckHr(status);

                IntPtr results = IntPtr.Zero;
                CheckHr(getResults(dialogPtr, out results));
                List<string> paths;
                CheckHr(QueryResultsVtable(results, out paths));
                return paths.ToArray();
            }
            finally
            {
                if (folderPtr != IntPtr.Zero) { Marshal.Release(folderPtr); }
                if (dialogPtr != IntPtr.Zero) { Marshal.Release(dialogPtr); }
                if (uninit) { CoUninitialize(); }
            }
        }

        [DllImport("ole32.dll")]
        private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint clsContext, ref Guid iid, out IntPtr ppv);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetOptionsDelegate(IntPtr self, uint options);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetOptionsDelegate(IntPtr self, out uint options);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetFolderDelegate(IntPtr self, IntPtr item);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetTitleDelegate(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string title);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ShowDelegate(IntPtr self, IntPtr parent);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetResultsDelegate(IntPtr self, out IntPtr results);

        internal static uint VerifyConfiguration(string initialFolder)
        {
            int initHr = CoInitializeEx(IntPtr.Zero, CoinitApartmentThreaded);
            bool uninit = initHr >= 0;
            IntPtr dialogPtr = IntPtr.Zero;
            IntPtr folderPtr = IntPtr.Zero;
            try
            {
                Guid clsid = new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
                Guid dialogIid = new Guid("d57c7288-d4ad-4768-be02-9d969532d960");
                CheckHr(CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref dialogIid, out dialogPtr));
                IntPtr vtable = Marshal.ReadIntPtr(dialogPtr);
                SetOptionsDelegate setOptions = (SetOptionsDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 9 * IntPtr.Size), typeof(SetOptionsDelegate));
                GetOptionsDelegate getOptions = (GetOptionsDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 10 * IntPtr.Size), typeof(GetOptionsDelegate));
                SetTitleDelegate setTitle = (SetTitleDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 17 * IntPtr.Size), typeof(SetTitleDelegate));

                uint options;
                CheckHr(getOptions(dialogPtr, out options));
                CheckHr(setOptions(dialogPtr, options | FosNoChangeDir | FosPickFolders | FosForceFileSystem | FosAllowMultiSelect));
                CheckHr(setTitle(dialogPtr, "选择测试数据目录（可多选）"));
                if (!string.IsNullOrEmpty(initialFolder) && System.IO.Directory.Exists(initialFolder))
                {
                    Guid itemIid = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe");
                    if (SHCreateItemFromParsingName(initialFolder, IntPtr.Zero, ref itemIid, out folderPtr) >= 0 && folderPtr != IntPtr.Zero)
                    {
                        SetFolderDelegate setFolder = (SetFolderDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 12 * IntPtr.Size), typeof(SetFolderDelegate));
                        setFolder(dialogPtr, folderPtr);
                    }
                }
                uint after;
                CheckHr(getOptions(dialogPtr, out after));
                return after;
            }
            finally
            {
                if (folderPtr != IntPtr.Zero) { Marshal.Release(folderPtr); }
                if (dialogPtr != IntPtr.Zero) { Marshal.Release(dialogPtr); }
                if (uninit) { CoUninitialize(); }
            }
        }
    }

    public static class UsedBlockFolderPicker
    {
        public static string[] PickFolders(IntPtr ownerHandle, string initialFolder)
        {
            return NativeFolderDialog.Pick(ownerHandle, initialFolder);
        }

        public static uint VerifyDialogConfiguration(string initialFolder)
        {
            return NativeFolderDialog.VerifyConfiguration(initialFolder);
        }

        public static uint VerifyDialogConfigurationSta(string initialFolder)
        {
            uint result = 0;
            Exception failure = null;
            System.Threading.Thread thread = new System.Threading.Thread(delegate()
            {
                try { result = NativeFolderDialog.VerifyConfiguration(initialFolder); }
                catch (Exception ex) { failure = ex; }
            });
            thread.IsBackground = true;
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.Start();
            if (!thread.Join(15000)) { throw new System.TimeoutException("STA 目录对话框配置自检超时。"); }
            if (failure != null) { throw new System.InvalidOperationException("STA 目录对话框配置自检失败：" + failure.Message, failure); }
            return result;
        }
    }
}
