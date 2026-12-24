// Helpers for MarkdownEditor.razor: change the text around the selection of a textarea and say what the
// text is now. Blazor keeps the value; this only does what needs the selection.
window.deployerMarkdown = {
    // Puts `before` and `after` around the selection (or around `placeholder` when nothing is selected).
    wrap(id, before, after, placeholder) {
        const box = document.getElementById(id);
        if (!box) return null;
        const start = box.selectionStart, end = box.selectionEnd;
        const chosen = box.value.slice(start, end) || placeholder;
        box.value = box.value.slice(0, start) + before + chosen + after + box.value.slice(end);
        box.focus();
        box.setSelectionRange(start + before.length, start + before.length + chosen.length);
        return box.value;
    },
    // Starts every selected line with `prefix` ("- ", "1. ", "> ", "## "); takes it off again if all have it.
    prefixLines(id, prefix) {
        const box = document.getElementById(id);
        if (!box) return null;
        const start = box.value.lastIndexOf("\n", box.selectionStart - 1) + 1;
        let end = box.value.indexOf("\n", box.selectionEnd);
        if (end < 0) end = box.value.length;
        const lines = box.value.slice(start, end).split("\n");
        const all = lines.every(line => line.startsWith(prefix));
        const changed = lines.map(line => all ? line.slice(prefix.length) : prefix + line).join("\n");
        box.value = box.value.slice(0, start) + changed + box.value.slice(end);
        box.focus();
        box.setSelectionRange(start, start + changed.length);
        return box.value;
    },
};
