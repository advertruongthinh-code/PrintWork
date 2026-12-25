using System;
using System.Diagnostics;
using System.IO;
using System.Resources;
using System.Windows.Forms;

namespace PrintWork.Launcher
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string? exe = LauncherTarget.Resolve(baseDir, LauncherTarget.DataDirectory());
            if (exe is null)
            {
                var strings = new ResourceManager("PrintWork.Launcher.Strings", typeof(Program).Assembly);
                MessageBox.Show(strings.GetString("Launcher_NoValidVersion"), strings.GetString("Launcher_Title"),
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
            using Process? _ = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                Arguments = LauncherTarget.JoinArguments(args),
                WorkingDirectory = Path.GetDirectoryName(exe) ?? baseDir,
            });
            return 0;
        }
    }
}
