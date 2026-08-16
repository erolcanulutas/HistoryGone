using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

namespace HistoryGone
{
    internal sealed class MainForm : Form
    {
        private readonly RadioButton _keepPinned;
        private readonly RadioButton _clearAll;
        private readonly RadioButton _skipJumpLists;
        private readonly CheckBox _restartExplorer;
        private readonly Button _preview;
        private readonly Button _clean;
        private readonly TextBox _log;
        private readonly Label _status;

        public MainForm()
        {
            Text = "HistoryGone";
            ApplyOwnIcon();
            ClientSize = new Size(520, 460);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = SystemFonts.MessageBoxFont;

            var title = new Label
            {
                Text = "Clear Windows recent-files history.",
                Location = new Point(12, 12),
                AutoSize = true
            };

            var group = new GroupBox
            {
                Text = "Jump lists (taskbar / Quick Access)",
                Location = new Point(12, 38),
                Size = new Size(496, 96)
            };
            _keepPinned = new RadioButton
            {
                Text = "Clear recent items, keep pinned ones",
                Location = new Point(12, 20),
                AutoSize = true,
                Checked = true
            };
            _clearAll = new RadioButton
            {
                Text = "Clear everything, including pinned items",
                Location = new Point(12, 44),
                AutoSize = true
            };
            _skipJumpLists = new RadioButton
            {
                Text = "Leave jump lists alone",
                Location = new Point(12, 68),
                AutoSize = true
            };
            group.Controls.Add(_keepPinned);
            group.Controls.Add(_clearAll);
            group.Controls.Add(_skipJumpLists);

            _restartExplorer = new CheckBox
            {
                Text = "Restart Explorer when done",
                Location = new Point(14, 142),
                AutoSize = true
            };

            _preview = new Button
            {
                Text = "Preview",
                Location = new Point(12, 170),
                Size = new Size(90, 26)
            };
            _preview.Click += delegate { Start(true); };

            _clean = new Button
            {
                Text = "Clean now",
                Location = new Point(110, 170),
                Size = new Size(90, 26)
            };
            _clean.Click += delegate { OnClean(); };

            _log = new TextBox
            {
                Location = new Point(12, 206),
                Size = new Size(496, 200),
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                BackColor = SystemColors.Window
            };

            _status = new Label
            {
                Text = "Ready.",
                Location = new Point(12, 416),
                Size = new Size(496, 32)
            };

            Controls.Add(title);
            Controls.Add(group);
            Controls.Add(_restartExplorer);
            Controls.Add(_preview);
            Controls.Add(_clean);
            Controls.Add(_log);
            Controls.Add(_status);
        }

        private JumpMode SelectedMode()
        {
            if (_clearAll.Checked) return JumpMode.All;
            if (_skipJumpLists.Checked) return JumpMode.Skip;
            return JumpMode.KeepPinned;
        }

        private void OnClean()
        {
            string message = "Permanently delete your recent-files history?" +
                             Environment.NewLine + Environment.NewLine +
                             "This cannot be undone.";
            if (SelectedMode() == JumpMode.All)
            {
                message = "Permanently delete your recent-files history AND your " +
                          "pinned jump-list items?" + Environment.NewLine +
                          Environment.NewLine +
                          "Pinned Quick Access folders will be lost. This cannot be undone.";
            }

            DialogResult answer = MessageBox.Show(this, message, "Confirm cleanup",
                                                  MessageBoxButtons.YesNo,
                                                  MessageBoxIcon.Warning);
            if (answer == DialogResult.Yes) Start(false);
        }

        private void Start(bool dryRun)
        {
            _log.Clear();
            SetBusy(true);
            _status.Text = dryRun ? "Previewing..." : "Cleaning...";

            JumpMode mode = SelectedMode();
            bool restart = _restartExplorer.Checked && !dryRun;

            // COM wants an apartment, and the shell interfaces are happiest in
            // an STA one - so the worker declares its own.
            var worker = new Thread(delegate () { Run(mode, dryRun, restart); });
            worker.SetApartmentState(ApartmentState.STA);
            worker.IsBackground = true;
            worker.Start();
        }

        private void Run(JumpMode mode, bool dryRun, bool restart)
        {
            string summary;
            try
            {
                CleanResult result = Cleaner.Clean(mode, dryRun, Log);
                if (dryRun)
                {
                    summary = "Preview complete. Nothing was deleted.";
                    if (result.Entries > 0)
                        summary += " " + result.Entries + " history entry(ies) would be cleared.";
                    if (result.Kept > 0)
                        summary += " " + result.Kept + " file(s) hold pinned items.";
                }
                else
                {
                    summary = "Done. Removed " + result.Removed + "; " +
                              result.Skipped + " still in use.";
                    if (result.Entries > 0)
                        summary += " Cleared " + result.Entries + " history entry(ies).";
                    if (result.Kept > 0)
                        summary += " " + result.Kept + " file(s) kept for their pins.";
                    if (restart)
                    {
                        Log(Environment.NewLine + "Restarting Explorer...");
                        Cleaner.RestartExplorer();
                        summary += " Explorer restarted.";
                    }
                }
            }
            catch (Exception error)
            {
                Log(Environment.NewLine + "Error: " + error.Message);
                summary = "Failed. See log.";
            }

            Finish(summary);
        }

        /// <summary>Called from the worker thread; hops back to the UI thread.</summary>
        private void Log(string line)
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke((Action)delegate
                {
                    _log.AppendText(line + Environment.NewLine);
                });
            }
            catch (Exception)
            {
                // Window closed mid-run; nothing left to write to.
            }
        }

        private void Finish(string summary)
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke((Action)delegate
                {
                    _status.Text = summary;
                    SetBusy(false);
                });
            }
            catch (Exception)
            {
            }
        }

        private void SetBusy(bool busy)
        {
            _preview.Enabled = !busy;
            _clean.Enabled = !busy;
        }

        // -- window icon ------------------------------------------------------

        // /win32icon: only gives the *file* its icon in Explorer. The title bar
        // and the taskbar button both come from Form.Icon, which otherwise
        // stays the stock WinForms icon.
        //
        // Form.Icon has to be a real multi-size Icon: hand it a single bitmap
        // and every size gets rescaled from that one. So the .ico is embedded
        // as a managed resource (/resource:) and loaded whole, letting Windows
        // pick 16px for the title bar and a larger size for the taskbar.
        // Setting it here in the constructor means it is in place before the
        // window handle exists, so nothing has to be repainted afterwards.
        private void ApplyOwnIcon()
        {
            try
            {
                using (Stream stream = Assembly.GetExecutingAssembly()
                           .GetManifestResourceStream(IconResourceName))
                {
                    if (stream != null) Icon = new Icon(stream);
                }
            }
            catch (Exception)
            {
                // Keep the stock icon rather than failing to start.
            }
        }

        private const string IconResourceName = "HistoryGone.ico";
    }
}
