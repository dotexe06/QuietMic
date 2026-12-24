// QuietMic setup and uninstaller. Compiled together with QuietMic.cs to share its look and
// device code. With an embedded "payload.zip" it installs; without one it uninstalls.
//   /quiet           no windows
//   /test <folder>   keeps everything inside that folder and a separate registry key
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace QuietMic
{
    static class Setup
    {
        public const string Version = "1.0.1";
        const string Page = "https://github.com/dotexe06/QuietMic";
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        static readonly string[] Files = { "QuietMic.exe", "deep_filter.dll", "THIRD-PARTY-LICENSE.txt", "Uninstall.exe" };

        static string dir, startMenu, desktop, keyName = "QuietMic", testRoot;

        static string AppExe { get { return Path.Combine(dir, "QuietMic.exe"); } }
        static string StartLink { get { return Path.Combine(startMenu, "QuietMic.lnk"); } }
        static string DesktopLink { get { return Path.Combine(desktop, "QuietMic.lnk"); } }

        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static int Main(string[] args)
        {
            bool quiet = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "/quiet") quiet = true;
                else if (args[i] == "/test" && i + 1 < args.Length) testRoot = Path.GetFullPath(args[++i]);
            }
            bool installing = Assembly.GetExecutingAssembly().GetManifestResourceInfo("payload.zip") != null;
            // User folders only, so no administrator rights are needed and settings.ini can be saved.
            dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\QuietMic");
            startMenu = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (testRoot != null)
            {
                dir = Path.Combine(testRoot, "app"); startMenu = Path.Combine(testRoot, "start"); desktop = Path.Combine(testRoot, "desktop");
                keyName = "QuietMic-SetupTest";
            }
            if (!installing) dir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');

            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (!quiet && installing) { Application.Run(new SetupForm()); return 0; }
            if (!quiet && MessageBox.Show("Remove QuietMic and its settings from this PC?" + Environment.NewLine + Environment.NewLine +
                "VB-CABLE is a separate program and stays installed.", "Uninstall QuietMic", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 1;
            try
            {
                if (installing) Install(true); else Uninstall();
                if (!quiet) MessageBox.Show("QuietMic was removed.", "Uninstall QuietMic");
                return 0;
            }
            catch (Exception ex)
            {
                if (!quiet) MessageBox.Show("Could not finish: " + ex.Message, "QuietMic", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        // ---- running copies
        static List<Process> Running(bool ours)
        {
            var found = new List<Process>();
            foreach (var p in Process.GetProcessesByName("QuietMic"))
            {
                bool same = false;
                try { same = string.Equals(p.MainModule.FileName, AppExe, StringComparison.OrdinalIgnoreCase); }
                catch (Exception) { }
                if (same == ours) found.Add(p);
            }
            return found;
        }

        public static bool IsOpen { get { return Running(true).Count > 0; } }
        public static bool OtherCopyOpen { get { return Running(false).Count > 0; } }

        static void CloseApp()
        {
            foreach (var p in Running(true))
            {
                // While hidden near the clock it has no window to close. Its settings are already saved.
                if (!p.CloseMainWindow() || !p.WaitForExit(5000)) { try { p.Kill(); } catch (InvalidOperationException) { } }
                if (!p.WaitForExit(5000)) throw new IOException("QuietMic is still open. Close it and try again.");
            }
        }

        // ---- install
        public static void Install(bool desktopShortcut)
        {
            CloseApp();
            Directory.CreateDirectory(dir);
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
            using (var zip = new ZipArchive(s, ZipArchiveMode.Read))
            {
                // Unpack everything first, so a full disk cannot leave a half-updated app.
                foreach (string name in Files)
                {
                    var entry = zip.GetEntry(name);
                    if (entry == null) throw new InvalidDataException("The setup file is damaged. Download it again.");
                    using (var from = entry.Open())
                    using (var to = File.Create(Path.Combine(dir, name + ".new"))) from.CopyTo(to);
                }
            }
            long size = 0;
            foreach (string name in Files)
            {
                string path = Path.Combine(dir, name);
                File.Delete(path);
                File.Move(path + ".new", path);
                size += new FileInfo(path).Length;
            }

            Directory.CreateDirectory(startMenu);
            Link(StartLink);
            if (desktopShortcut) { Directory.CreateDirectory(desktop); Link(DesktopLink); }

            string uninstall = "\"" + Path.Combine(dir, "Uninstall.exe") + "\"";
            using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey + keyName))
            {
                k.SetValue("DisplayName", "QuietMic");
                k.SetValue("DisplayVersion", Version);
                k.SetValue("Publisher", "dotexe06");
                k.SetValue("DisplayIcon", AppExe);
                k.SetValue("InstallLocation", dir);
                k.SetValue("URLInfoAbout", Page);
                k.SetValue("UninstallString", uninstall);
                k.SetValue("QuietUninstallString", uninstall + " /quiet");
                k.SetValue("EstimatedSize", (int)(size / 1024), RegistryValueKind.DWord);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
        }

        static object Shell() { return Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")); }
        static object Call(object o, string name, BindingFlags kind, params object[] a) { return o.GetType().InvokeMember(name, kind, null, o, a); }

        static void Link(string path)
        {
            object link = Call(Shell(), "CreateShortcut", BindingFlags.InvokeMethod, path);
            Call(link, "TargetPath", BindingFlags.SetProperty, AppExe);
            Call(link, "WorkingDirectory", BindingFlags.SetProperty, dir);
            Call(link, "Description", BindingFlags.SetProperty, "Noise removal and voice changer for your microphone");
            Call(link, "Save", BindingFlags.InvokeMethod);
        }

        static void RemoveLink(string path)
        {
            if (!File.Exists(path)) return;
            object link = Call(Shell(), "CreateShortcut", BindingFlags.InvokeMethod, path);
            string target = Call(link, "TargetPath", BindingFlags.GetProperty) as string;
            if (string.Equals(target, AppExe, StringComparison.OrdinalIgnoreCase)) File.Delete(path); // never someone's own shortcut
        }

        public static void OpenApp() { Process.Start(new ProcessStartInfo(AppExe) { WorkingDirectory = dir }); }

        // ---- uninstall: removes only files that QuietMic made
        static void Uninstall()
        {
            if (!File.Exists(AppExe)) throw new FileNotFoundException("QuietMic was not found next to the uninstaller.");
            CloseApp();
            RemoveLink(StartLink);
            RemoveLink(DesktopLink);
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                string run = k == null ? null : k.GetValue("QuietMic") as string;
                if (run != null && run.StartsWith("\"" + AppExe + "\"", StringComparison.OrdinalIgnoreCase)) k.DeleteValue("QuietMic", false);
            }
            string self = Path.Combine(dir, "Uninstall.exe");
            foreach (string name in Files) if (name != "Uninstall.exe") File.Delete(Path.Combine(dir, name));
            File.Delete(Path.Combine(dir, "settings.ini"));
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKey + keyName, false);
            // A running program cannot delete itself. rmdir only removes the folder if it is empty.
            var cmd = new ProcessStartInfo("cmd.exe", "/d /c \"ping -n 3 127.0.0.1 >nul & del \"" + self + "\" & rmdir \"" + dir + "\"\"");
            cmd.UseShellExecute = false;
            cmd.CreateNoWindow = true;
            cmd.WorkingDirectory = Path.GetTempPath();
            Process.Start(cmd);
        }

        // ---- things QuietMic needs
        public static bool HasCable()
        {
            try { foreach (var d in Wasapi.List(Wasapi.Render)) if (d.IsCable) return true; }
            catch (Exception) { }
            return false;
        }

        public static bool HasRuntime() { return File.Exists(Path.Combine(Environment.SystemDirectory, "vcruntime140.dll")); }
    }

    class SetupForm : Form
    {
        readonly Label title = new Label(), text = new Label();
        readonly Toggle shortcut = new Toggle();
        readonly SoftButton main = new SoftButton(), extra = new SoftButton();
        Action mainAction, extraAction;
        bool busy;

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attribute, ref int value, int size);

        public SetupForm()
        {
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "QuietMic Setup";
            Font = new Font("Segoe UI", 9.5f);
            BackColor = Theme.Back;
            ForeColor = Theme.Ink;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(480, 330);
            Icon = Theme.MakeIcon(true);

            var logo = new PictureBox();
            logo.SizeMode = PictureBoxSizeMode.StretchImage;
            logo.Image = Theme.Logo(96, true);
            Put(this, logo, 20, 20, 48, 48);
            title.Font = new Font("Segoe UI Semibold", 15f);
            Put(this, title, 82, 27, 380, 34);
            var card = new Card();
            Put(this, card, 20, 86, 440, 176);
            Put(card, text, 16, 14, 408, 118);
            shortcut.Text = "Add a desktop shortcut";
            shortcut.Checked = true;
            Put(card, shortcut, 16, 138, 300, 26);
            Put(this, extra, 20, 276, 200, 38);
            Put(this, main, 300, 276, 160, 38);
            ResumeLayout(false);
            PerformLayout();

            main.Click += delegate { mainAction(); };
            extra.Click += delegate { extraAction(); };
            FormClosing += delegate(object s, FormClosingEventArgs e) { if (busy) e.Cancel = true; };
            AcceptButton = main;
            ShowStart();
        }

        static void Put(Control parent, Control c, int x, int y, int w, int h) { c.SetBounds(x, y, w, h); parent.Controls.Add(c); }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int dark = 1;
            DwmSetWindowAttribute(Handle, 20, ref dark, 4);
        }

        void Buttons(string mainText, Action onMain, string extraText, Action onExtra)
        {
            main.Text = mainText; mainAction = onMain; main.Fill = Theme.GreenButton; main.Enabled = true;
            extra.Visible = extraText != null; extra.Text = extraText ?? ""; extraAction = onExtra;
        }

        public void ShowStart()
        {
            title.Text = "Install QuietMic " + Setup.Version;
            text.Text = "Removes background noise from your microphone, with a voice changer." + Environment.NewLine + Environment.NewLine
                + "Installs for you only, so it does not need administrator rights. You can remove it any time in Windows Settings > Apps."
                + (Setup.IsOpen ? Environment.NewLine + Environment.NewLine + "QuietMic is open and will be closed. Your settings are kept." : "");
            Buttons("Install", Begin, null, null);
        }

        void Begin()
        {
            busy = true;
            main.Enabled = false; shortcut.Enabled = false;
            main.Text = "Installing...";
            bool link = shortcut.Checked;
            string error = null;
            var t = new Thread(delegate()
            {
                try { Setup.Install(link); } catch (Exception ex) { error = ex.Message; }
                BeginInvoke((Action)delegate { busy = false; if (error == null) ShowDone(Setup.HasCable(), Setup.HasRuntime(), Setup.OtherCopyOpen); else ShowError(error); });
            });
            t.SetApartmentState(ApartmentState.STA); // shortcuts are made through COM
            t.IsBackground = true;
            t.Start();
        }

        void ShowError(string error)
        {
            title.Text = "Could not install";
            text.Text = error;
            shortcut.Enabled = true;
            Buttons("Try again", Begin, null, null);
        }

        public void ShowDone(bool cable, bool runtime, bool otherCopy)
        {
            title.Text = "QuietMic is installed";
            shortcut.Visible = false;
            text.Height = card_(text, 148);
            string n = Environment.NewLine;
            if (!runtime)
            {
                text.Text = "QuietMic also needs a free Microsoft file, the Visual C++ x64 runtime. Download and install it, then open QuietMic."
                    + (cable ? "" : n + n + "Other apps hear QuietMic through VB-CABLE, which is free too. Get it from vb-audio.com/Cable and restart the PC.");
                Buttons("Open QuietMic", Launch, "Get Microsoft runtime", delegate { Process.Start("https://aka.ms/vs/17/release/vc_redist.x64.exe"); });
                return;
            }
            if (!cable)
            {
                text.Text = "One more step: other apps hear QuietMic through VB-CABLE, a free program." + n + n
                    + "1. Click Get VB-CABLE, download it and extract the zip." + n
                    + "2. Right-click VBCABLE_Setup_x64, choose Run as administrator." + n
                    + "3. Restart the PC, then open QuietMic.";
                Buttons("Open QuietMic", Launch, "Get VB-CABLE", delegate { Process.Start("https://vb-audio.com/Cable/"); });
                return;
            }
            text.Text = "Open QuietMic and click Start." + n + n + "In Discord or your game, choose CABLE Output (VB-Audio Virtual Cable) as the microphone."
                + (otherCopy ? n + n + "Another copy of QuietMic is open. Quit it first to use this one." : "");
            Buttons("Open QuietMic", Launch, null, null);
        }

        static int card_(Control c, int h) { return (int)Math.Round(h * c.Width / 408.0); } // follows display scaling

        void Launch() { Setup.OpenApp(); Close(); }
    }
}
