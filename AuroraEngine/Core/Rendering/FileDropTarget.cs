using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.UI;
using ArctisAurora.Core.UI.Files;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace ArctisAurora.EngineWork.Rendering
{
    // Files another Windows program drags over a window, posted to InputHandler.
    internal sealed unsafe class FileDropTarget : FileDropTarget.IDropTarget
    {
        private static readonly LogChannel Log = LogChannel.For("FileDrop");

        private static bool isStarted;
        private static bool isReady;

        private readonly RenderWindow window;
        private readonly IntPtr hwnd;

        // the drag over the window
        private string[]? paths;
        private Vector2 position;

        private FileDropTarget(RenderWindow window)
        {
            this.window = window;
            hwnd = window.os.Hwnd;
        }

        #region ---- registering ----
        // Takes files over a window, when the application opens any.
        internal static void Register(RenderWindow window)
        {
            if (DroppedFilesControl.open == null || !Start()) return;

            int result = RegisterDragDrop(window.os.Hwnd, new FileDropTarget(window));
            if (result < 0) Log.Warn($"a window takes no dropped files: 0x{result:X8}");
        }

        internal static void Revoke(AGlfwWindow window)
        {
            if (isReady) RevokeDragDrop(window.Hwnd);
        }

        private static bool Start()
        {
            if (isStarted) return isReady;
            isStarted = true;

            int result = OleInitialize(IntPtr.Zero);
            isReady = result >= 0;
            if (!isReady) Log.Warn($"dropped files are off, the main thread is not a single-threaded apartment: 0x{result:X8}");
            return isReady;
        }
        #endregion

        #region ---- the drag ----
        public int DragEnter(IDataObject data, uint keys, ScreenPoint point, ref uint effect)
        {
            paths = Read(data);
            position = Local(point);
            if (paths != null) Post(InputEventKind.FileDragOver);
            effect = none;
            return 0;
        }

        public int DragOver(uint keys, ScreenPoint point, ref uint effect)
        {
            Vector2 now = Local(point);
            if (paths != null && now != position)
            {
                position = now;
                Post(InputEventKind.FileDragOver);
            }
            effect = paths == null ? none : Effect(effect);
            return 0;
        }

        public int DragLeave()
        {
            if (paths != null) Post(InputEventKind.FileDragLeave);
            paths = null;
            return 0;
        }

        // Never answers "moved", on which the other program would delete its file.
        public int Drop(IDataObject data, uint keys, ScreenPoint point, ref uint effect)
        {
            position = Local(point);
            if (paths != null) Post(InputEventKind.FileDrop);
            effect = paths != null && UIEngine.fileAnswer != FileDropAnswer.None ? effect & copy : none;
            paths = null;
            return 0;
        }

        // The cursor for what the last frame's drop target said.
        private static uint Effect(uint allowed)
        {
            FileDropAnswer answer = UIEngine.fileAnswer;
            if (answer == FileDropAnswer.None) return none;

            uint wanted = answer == FileDropAnswer.Move ? move : copy;
            return (allowed & wanted) != 0 ? wanted : allowed & (copy | move | link);
        }

        private void Post(InputEventKind kind) =>
            InputHandler.Post(new RawInputEvent { kind = kind, window = window, position = position, paths = paths!, timestamp = Engine.totalTime });

        private Vector2 Local(ScreenPoint point)
        {
            ScreenToClient(hwnd, ref point);
            return new Vector2(point.x, point.y);
        }

        // The files a drag carries; null when it carries none.
        private static string[]? Read(IDataObject data)
        {
            FORMATETC format = new FORMATETC { cfFormat = hDrop, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL };
            if (data.QueryGetData(ref format) != 0) return null;

            data.GetData(ref format, out STGMEDIUM medium);
            try
            {
                uint count = DragQueryFileW(medium.unionmember, uint.MaxValue, null, 0);
                string[] paths = new string[count];
                for (uint i = 0; i < count; i++)
                {
                    uint length = DragQueryFileW(medium.unionmember, i, null, 0);
                    char[] path = new char[length + 1];
                    fixed (char* first = path) DragQueryFileW(medium.unionmember, i, first, length + 1);
                    paths[i] = new string(path, 0, (int)length);
                }
                return paths;
            }
            finally
            {
                ReleaseStgMedium(ref medium);
            }
        }
        #endregion

        #region ---- Win32 ----
        // CF_HDROP
        private const short hDrop = 15;

        // DROPEFFECT_*
        private const uint none = 0;
        private const uint copy = 1;
        private const uint move = 2;
        private const uint link = 4;

        // POINTL
        [StructLayout(LayoutKind.Sequential)]
        internal struct ScreenPoint
        {
            public int x;
            public int y;
        }

        [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IDropTarget
        {
            [PreserveSig] int DragEnter(IDataObject data, uint keys, ScreenPoint point, ref uint effect);
            [PreserveSig] int DragOver(uint keys, ScreenPoint point, ref uint effect);
            [PreserveSig] int DragLeave();
            [PreserveSig] int Drop(IDataObject data, uint keys, ScreenPoint point, ref uint effect);
        }

        [DllImport("ole32.dll")]
        private static extern int OleInitialize(IntPtr reserved);

        [DllImport("ole32.dll")]
        private static extern int RegisterDragDrop(IntPtr hwnd, [MarshalAs(UnmanagedType.Interface)] IDropTarget target);

        [DllImport("ole32.dll")]
        private static extern int RevokeDragDrop(IntPtr hwnd);

        [DllImport("ole32.dll")]
        private static extern void ReleaseStgMedium(ref STGMEDIUM medium);

        [DllImport("shell32.dll")]
        private static extern uint DragQueryFileW(IntPtr drop, uint index, char* file, uint length);

        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hwnd, ref ScreenPoint point);
        #endregion
    }
}
