// Google-Forms-style "jump to the field that needs attention". Called from a stage screen when the
// user tries to advance with a required field still blank: scroll it into view, focus it, and flash a
// brief highlight so the eye lands on it. A served file (not inline) so the strict CSP stays intact.
window.losFocusField = function (id) {
    var el = document.getElementById(id);
    if (!el) { return; }

    el.scrollIntoView({ behavior: 'smooth', block: 'center' });

    // Focus after the smooth scroll starts; preventScroll so focus doesn't fight the scrollIntoView.
    try { el.focus({ preventScroll: true }); } catch (e) { /* some inputs refuse focus — the flash still lands */ }

    el.classList.remove('field-flash');
    // Force reflow so re-adding the class restarts the animation even on a repeat click.
    void el.offsetWidth;
    el.classList.add('field-flash');
    window.setTimeout(function () { el.classList.remove('field-flash'); }, 1600);
};

// "You have unsaved changes": typing on a stage screen marks it until the page says it saved. Used by UnsavedGuard.razor.
window.losUnsaved = (function () {
    var watching = false, dirty = false;
    // Searches, dialogs and the Admin's note are not part of the file being edited; uploads save at once.
    var ignore = '[type=search], [type=file], [role=dialog], [role=alertdialog], .admin-review, [data-no-dirty]';

    function typed(e) {
        if (watching && e.target.closest && !e.target.closest(ignore)) { dirty = true; }
    }
    document.addEventListener('input', typed);
    // Most boxes send their value on leaving, which can be after an auto-save has already taken the flag.
    document.addEventListener('change', typed);
    // Buttons that change the file without any typing (add or remove a row, pick a type) carry data-dirties.
    document.addEventListener('click', function (e) {
        if (watching && e.target.closest && e.target.closest('[data-dirties]')) { dirty = true; }
    }, true);
    window.addEventListener('beforeunload', function (e) {
        if (watching && dirty) { e.preventDefault(); e.returnValue = ''; }
    });

    return {
        watch: function (on) { watching = on; dirty = false; },
        clear: function () { dirty = false; },
        mark: function () { if (watching) { dirty = true; } },
        take: function () { var was = watching && dirty; dirty = false; return was; },
        leave: function () {
            if (!watching || !dirty) { return true; }
            if (!window.confirm('You have changes that are not saved. Leave without saving them?')) { return false; }
            dirty = false;
            return true;
        }
    };
})();
