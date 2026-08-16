"""Tkinter GUI for the Recent Items Cleaner."""

import queue
import threading
import tkinter as tk
from tkinter import messagebox, ttk

import cleaner

WINDOW_SIZE = "520x460"
POLL_MS = 50

JUMP_CHOICES = [
    ("Clear recent items, keep pinned ones", cleaner.JUMP_KEEP_PINNED),
    ("Clear everything, including pinned items", cleaner.JUMP_ALL),
    ("Leave jump lists alone", cleaner.JUMP_SKIP),
]


class App:
    def __init__(self, root: tk.Tk):
        self.root = root
        root.title("Recent Items Cleaner")
        root.geometry(WINDOW_SIZE)
        root.resizable(False, False)

        self.messages: queue.Queue = queue.Queue()
        self.jump_mode = tk.StringVar(value=cleaner.JUMP_KEEP_PINNED)
        self.restart_explorer = tk.BooleanVar(value=False)
        self.status = tk.StringVar(value="Ready.")

        frame = ttk.Frame(root, padding=12)
        frame.pack(fill="both", expand=True)

        ttk.Label(frame, text="Clear Windows recent-files history.").pack(anchor="w")

        jump = ttk.LabelFrame(frame, text="Jump lists (taskbar / Quick Access)",
                              padding=(8, 4))
        jump.pack(fill="x", pady=(10, 6))
        for text, value in JUMP_CHOICES:
            ttk.Radiobutton(jump, text=text, value=value,
                            variable=self.jump_mode).pack(anchor="w")

        ttk.Checkbutton(frame, text="Restart Explorer when done",
                        variable=self.restart_explorer).pack(anchor="w", pady=(0, 6))

        buttons = ttk.Frame(frame)
        buttons.pack(fill="x", pady=(0, 8))
        self.preview_btn = ttk.Button(buttons, text="Preview", command=self.on_preview)
        self.preview_btn.pack(side="left")
        self.clean_btn = ttk.Button(buttons, text="Clean now", command=self.on_clean)
        self.clean_btn.pack(side="left", padx=(8, 0))

        log_frame = ttk.Frame(frame)
        log_frame.pack(fill="both", expand=True)
        self.log_box = tk.Text(log_frame, wrap="none", state="disabled", height=8)
        scroll = ttk.Scrollbar(log_frame, orient="vertical", command=self.log_box.yview)
        self.log_box.configure(yscrollcommand=scroll.set)
        self.log_box.pack(side="left", fill="both", expand=True)
        scroll.pack(side="right", fill="y")

        ttk.Label(frame, textvariable=self.status).pack(anchor="w", pady=(8, 0))

        self.root.after(POLL_MS, self.drain)

    # -- log plumbing ----------------------------------------------------

    def log(self, line: str):
        """Called from the worker thread; the queue is drained on the main loop."""
        self.messages.put(line)

    def drain(self):
        try:
            while True:
                line = self.messages.get_nowait()
                self.log_box.configure(state="normal")
                self.log_box.insert("end", line + "\n")
                self.log_box.configure(state="disabled")
                self.log_box.see("end")
        except queue.Empty:
            pass
        self.root.after(POLL_MS, self.drain)

    def clear_log(self):
        self.log_box.configure(state="normal")
        self.log_box.delete("1.0", "end")
        self.log_box.configure(state="disabled")

    # -- actions ---------------------------------------------------------

    def on_preview(self):
        self.start_run(dry_run=True)

    def on_clean(self):
        message = ("Permanently delete your recent-files history?\n\n"
                   "This cannot be undone.")
        if self.jump_mode.get() == cleaner.JUMP_ALL:
            message = ("Permanently delete your recent-files history "
                       "AND your pinned jump-list items?\n\n"
                       "Pinned Quick Access folders will be lost. "
                       "This cannot be undone.")
        if not messagebox.askyesno("Confirm cleanup", message, parent=self.root):
            return
        self.start_run(dry_run=False)

    def start_run(self, dry_run: bool):
        self.clear_log()
        self.set_buttons(enabled=False)
        self.status.set("Previewing..." if dry_run else "Cleaning...")
        mode = self.jump_mode.get()
        restart = self.restart_explorer.get() and not dry_run
        threading.Thread(
            target=self.worker, args=(mode, dry_run, restart), daemon=True
        ).start()

    def worker(self, jump_mode: str, dry_run: bool, restart: bool):
        try:
            result = cleaner.clean(jump_mode, dry_run, self.log)
            if dry_run:
                summary = "Preview complete. Nothing was deleted."
                if result.entries:
                    summary += f" {result.entries} history entry(ies) would be cleared."
                if result.kept:
                    summary += f" {result.kept} file(s) hold pinned items."
            else:
                summary = f"Done. Removed {result.removed}; {result.skipped} still in use."
                if result.entries:
                    summary += f" Cleared {result.entries} history entry(ies)."
                if result.kept:
                    summary += f" {result.kept} file(s) kept for their pins."
                if restart:
                    self.log("\nRestarting Explorer...")
                    cleaner.restart_explorer()
                    summary += " Explorer restarted."
        except Exception as exc:  # never let a worker crash take the window down
            self.log(f"\nError: {exc}")
            summary = "Failed. See log."
        self.root.after(0, self.finish, summary)

    def finish(self, summary: str):
        self.status.set(summary)
        self.set_buttons(enabled=True)

    def set_buttons(self, enabled: bool):
        state = "normal" if enabled else "disabled"
        self.preview_btn.configure(state=state)
        self.clean_btn.configure(state=state)


def main():
    root = tk.Tk()
    App(root)
    root.mainloop()


if __name__ == "__main__":
    main()
