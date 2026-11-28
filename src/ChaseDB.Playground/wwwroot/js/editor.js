// Ctrl+Enter (or Cmd+Enter) in the SQL editor clicks the Run button.
window.chasedb = {
  init: function (editorId, runId) {
    const editor = document.getElementById(editorId);
    if (!editor || editor.dataset.wired) return;
    editor.dataset.wired = "1";
    editor.addEventListener("keydown", function (e) {
      if ((e.ctrlKey || e.metaKey) && e.key === "Enter") {
        e.preventDefault();
        const run = document.getElementById(runId);
        if (run) run.click();
      }
    });
  },
  focus: function (id) {
    const el = document.getElementById(id);
    if (el) el.focus();
  }
};
