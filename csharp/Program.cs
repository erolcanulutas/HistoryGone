using System;
using System.Windows.Forms;

namespace HistoryGone
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            // Console self-check, used by the build script to prove a compiled
            // exe can still parse jump lists and reach the shell APIs.
            foreach (string arg in args)
            {
                if (string.Equals(arg, "--selftest", StringComparison.OrdinalIgnoreCase))
                    return SelfTest.Run();
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }
    }
}
