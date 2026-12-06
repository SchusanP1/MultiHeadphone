// MultiHeadphone - Entry point (single instance that wakes the running tray window + DPI scaling).
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace MultiHeadphone
{
    internal static class Program
    {
        const string MutexName = "MultiHeadphone.SingleInstance";
        const string ShowEventName = "MultiHeadphone.ShowWindowEvent";

        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static int Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }

            if (args.Length > 0 && string.Equals(args[0], "--setup-virtual", StringComparison.OrdinalIgnoreCase))
            {
                try { return AudioDevices.SetupVirtualSpeakerName(); }
                catch { return 5; }
            }
            if (args.Length > 0 && string.Equals(args[0], "--restore-audio", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    AudioDevices.UnmuteAllAppSessions();
                    // Also restore default speaker to a real speaker if currently stuck on virtual speaker while app is stopped
                    System.Collections.Generic.List<AudioDeviceInfo> all = AudioDevices.ListDevices(EDataFlow.Render);
                    string def = AudioDevices.GetDefaultDeviceId(EDataFlow.Render);
                    AudioDeviceInfo vd = AudioDevices.FindVirtualSpeaker(all);
                    if (vd != null && string.Equals(def, vd.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (AudioDeviceInfo d in all)
                        {
                            if (!d.IsVirtualCable) { AudioDevices.SetDefaultRenderDevice(d.Id); break; }
                        }
                    }
                    return 0;
                }
                catch { return 5; }
            }

            bool created;
            using (Mutex mutex = new Mutex(true, MutexName, out created))
            {
                if (!created)
                {
                    // Already running (likely in the system tray) -> tell it to pop up!
                    try
                    {
                        using (EventWaitHandle ev = EventWaitHandle.OpenExisting(ShowEventName))
                        {
                            ev.Set();
                        }
                    }
                    catch { }
                    return 0;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                using (EventWaitHandle showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName))
                {
                    MainForm form = new MainForm();
                    bool startMinimized = false;
                    foreach (string a in args)
                        if (string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase)) startMinimized = true;

                    if (startMinimized)
                    {
                        form.WindowState = FormWindowState.Minimized;
                        form.ShowInTaskbar = true;
                        form.Shown += delegate { form.Hide(); };
                    }

                    volatile_stop = false;
                    Thread wakeThread = new Thread(new ThreadStart(delegate
                    {
                        while (!volatile_stop)
                        {
                            if (showEvent.WaitOne(500) && !volatile_stop && !form.IsDisposed)
                            {
                                try
                                {
                                    form.BeginInvoke(new Action(delegate
                                    {
                                        if (!form.IsDisposed) form.RestoreFromTray();
                                    }));
                                }
                                catch { }
                            }
                        }
                    }));
                    wakeThread.IsBackground = true;
                    wakeThread.Start();

                    Application.Run(form);
                    volatile_stop = true;
                    showEvent.Set();
                }
            }
            return 0;
        }

        static volatile bool volatile_stop;
    }
}
