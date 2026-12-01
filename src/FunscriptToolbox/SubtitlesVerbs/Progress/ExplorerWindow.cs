using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace FunscriptToolbox.SubtitlesVerbs.Progress
{
    /// <summary>
    /// 'Open folder' of the web UI (Windows): the File Explorer window of the folder brought to the front. Windows lets a process put a
    /// window in front only when it's the one the user works in (here the browser, not the application): without this, the window of
    /// Explorer opens behind the browser (only seen in the taskbar), except sometimes the first time.
    /// </summary>
    internal static class ExplorerWindow
    {
        /// <summary>Opens the folder (with a file selected, when given), then brings its window to the front (in the background, a few seconds at most).</summary>
        public static void Open(string folder, string selectedFile)
        {
            System.Diagnostics.Process.Start("explorer.exe", selectedFile != null ? $"/select,\"{selectedFile}\"" : $"\"{folder}\"");
            // (the Shell objects: on an STA thread)
            var thread = new Thread(() =>
            {
                try
                {
                    var deadline = Environment.TickCount64 + 5000;
                    while (Environment.TickCount64 < deadline)
                    {
                        Thread.Sleep(300);
                        var window = FindWindowOf(folder);
                        if (window != IntPtr.Zero)
                        {
                            BringToFront(window);
                            return;
                        }
                    }
                }
                catch (Exception)
                {
                    // (only a convenience: the folder is open anyway)
                }
            })
            { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        /// <summary>The window of File Explorer that shows this folder (the Shell's list of its windows), IntPtr.Zero: none (yet).</summary>
        private static IntPtr FindWindowOf(string folder)
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null)
                return IntPtr.Zero;
            dynamic shell = Activator.CreateInstance(shellType);
            try
            {
                var wanted = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
                foreach (dynamic window in shell.Windows())
                {
                    try
                    {
                        string path = window.Document?.Folder?.Self?.Path;
                        if (path != null && string.Equals(Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar), wanted, StringComparison.OrdinalIgnoreCase))
                            return new IntPtr((long)window.HWND);
                    }
                    catch (Exception)
                    {
                        // (a window that is not a folder, ex. a page of Control Panel)
                    }
                }
                return IntPtr.Zero;
            }
            finally
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }

        /// <summary>
        /// The window in front: restored if minimized, then put in front with the input of the window in front now (the browser) attached
        /// for a moment (what Windows asks before it accepts SetForegroundWindow from another process).
        /// </summary>
        private static void BringToFront(IntPtr window)
        {
            if (IsIconic(window))
                ShowWindow(window, SW_RESTORE);
            var foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
            var thisThread = GetCurrentThreadId();
            var attached = foregroundThread != 0 && foregroundThread != thisThread && AttachThreadInput(thisThread, foregroundThread, true);
            try
            {
                BringWindowToTop(window);
                SetForegroundWindow(window);
            }
            finally
            {
                if (attached)
                    AttachThreadInput(thisThread, foregroundThread, false);
            }
        }

        private const int SW_RESTORE = 9;
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr lpdwProcessId);
        [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    }
}
