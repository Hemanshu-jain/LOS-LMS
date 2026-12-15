// Keyboard support for the whole app. Everything here runs in the browser: no key press goes to the server,
// only the click that a shortcut ends in.
//
// Markup this file reads:
//   data-shortcut="save" | "complete" | "focus-complete"   stage action buttons (StageSubHeader)
//   data-stage="1".."8"                                    links to unlocked stages (StageStepper)
//   [aria-modal="true"]                                    a popup; inside it data-esc marks the button Esc
//                                                          presses and data-autofocus where focus starts
//   data-enter-clicks                                      a one-line field whose Enter presses the button after it
//   data-date, data-date-open                             the typed box and the calendar button of a date box (DateField)
//   data-shortcuts-help                                    opens the list of shortcuts
//   details[data-menu]                                     a drop-down list: Esc, a click elsewhere or a choice closes it
//   details[data-remember="key"]                           open or closed is kept in this browser
(() => {
    const visible = (el) => el.getClientRects().length > 0;
    const topPopup = () => [...document.querySelectorAll('[aria-modal="true"]')].filter(visible).pop() ?? null;
    const helpList = () => document.getElementById('shortcuts-help');

    const FOCUSABLE = 'a[href], button:not(:disabled), input:not(:disabled), select:not(:disabled), '
        + 'textarea:not(:disabled), iframe, [tabindex="0"]';

    const isTyping = (el) => !!el && (el.isContentEditable || /^(INPUT|SELECT|TEXTAREA)$/.test(el.tagName));

    // A field sends its value when it loses focus. Leave it first, so Ctrl+S saves what was just typed.
    function press(button) {
        if (!button || button.disabled) return;
        const field = document.activeElement;
        field?.blur();
        button.click();
        if (isTyping(field)) field.focus({ preventScroll: true });
    }

    function openCalendar(box) {
        const picker = box?.closest('.date-field').querySelector('.date-native');
        if (picker && !picker.disabled) picker.showPicker();
    }

    function keepTabInside(e, popup) {
        const items = [...popup.querySelectorAll(FOCUSABLE)].filter((el) => visible(el) && el.tabIndex >= 0);
        if (items.length === 0) { e.preventDefault(); return; }

        const first = items[0];
        const last = items[items.length - 1];
        const at = document.activeElement;
        const outside = !popup.contains(at) || at === popup;

        if (e.shiftKey ? outside || at === first : !popup.contains(at) || at === last) {
            e.preventDefault();
            (e.shiftKey ? last : first).focus();
        }
    }

    document.addEventListener('keydown', (e) => {
        if (e.isComposing || helpList()?.open) return;

        if (e.altKey && e.key === 'ArrowDown' && e.target.matches?.('[data-date]')) {
            e.preventDefault();
            openCalendar(e.target);
            return;
        }

        const save = e.ctrlKey && !e.altKey && !e.shiftKey && e.code === 'KeyS';
        const complete = e.ctrlKey && !e.altKey && !e.shiftKey && e.key === 'Enter';
        const popup = topPopup();

        if (popup) {
            if (e.key === 'Escape') { e.preventDefault(); popup.querySelector('[data-esc]')?.click(); }
            else if (e.key === 'Tab') keepTabInside(e, popup);
            // A key held down from the press that opened the popup must not also answer it.
            else if (save || complete || (e.key === 'Enter' && e.repeat && e.target.tagName !== 'TEXTAREA')) e.preventDefault();
            return;
        }

        const menu = e.key === 'Escape' && document.querySelector('details[data-menu][open]');
        if (menu) {
            e.preventDefault();
            if (menu.contains(document.activeElement)) menu.querySelector('summary').focus();
            menu.open = false;
            return;
        }

        if (e.key === 'Enter' && !e.repeat && e.target.matches?.('[data-enter-clicks]')) {
            press(e.target.nextElementSibling);
            return;
        }

        if (save && document.querySelector('.stage-actions')) {
            e.preventDefault(); // never the browser's own "save page"
            if (!e.repeat) press(document.querySelector('[data-shortcut="save"]'));
            return;
        }

        if (complete && document.querySelector('.stage-actions')) {
            // Always stop the key here: the browser would otherwise use the same press on the button focused below.
            e.preventDefault();
            if (e.repeat) return;
            const main = document.querySelector('[data-shortcut="complete"]');
            if (main) press(main);
            else document.querySelector('[data-shortcut="focus-complete"]')?.focus();
            return;
        }

        if (e.altKey && !e.ctrlKey && !e.shiftKey && /^Digit[1-8]$/.test(e.code)) {
            const link = document.querySelector(`a[data-stage="${e.code.slice(5)}"]`);
            if (link) { e.preventDefault(); link.click(); }
            return;
        }

        if (e.ctrlKey || e.altKey || e.metaKey || isTyping(e.target)) return;

        if (e.key === '?' && helpList()) { e.preventDefault(); helpList().showModal(); }

        if (e.key === '/') {
            const search = document.getElementById('app-search');
            if (search) { e.preventDefault(); search.focus(); search.select(); }
        }
    });

    document.addEventListener('click', (e) => {
        if (e.target.closest?.('[data-shortcuts-help]')) helpList()?.showModal();

        openCalendar(e.target.closest?.('[data-date-open]'));

        const menu = document.querySelector('details[data-menu][open]');
        const chosen = menu?.contains(e.target) && e.target.closest('button, a');
        if (menu && (chosen || !menu.contains(e.target))) {
            if (chosen) menu.querySelector('summary').focus(); // the choice is about to disappear with the list
            menu.open = false;
        }

        // Saved on the click (Enter and Space send one too), not on 'toggle', which also fires when the page is redrawn.
        const strip = e.target.closest?.('details[data-remember] > summary')?.parentElement;
        if (strip) {
            try { localStorage.setItem(strip.dataset.remember, strip.open ? '' : '1'); } catch { /* private window */ }
        }
    });

    // A picked date: carry on typing from the date box, not from the unseen one behind it.
    document.addEventListener('change', (e) => {
        if (e.target.matches?.('.date-native')) e.target.closest('.date-field').querySelector('[data-date]').focus();
    });

    const restored = new WeakSet();
    function restoreOpen() {
        for (const strip of document.querySelectorAll('details[data-remember]')) {
            if (restored.has(strip)) continue;
            restored.add(strip);
            try { strip.open = localStorage.getItem(strip.dataset.remember) === '1'; } catch { /* private window */ }
        }
    }
    restoreOpen();

    // Popups come and go with Blazor's rendering. When one opens, move focus into it; when it closes, give focus
    // back to whatever opened it, unless the page has already put it somewhere else.
    const open = [];
    new MutationObserver(() => {
        restoreOpen();

        while (open.length && !(open[open.length - 1].popup.isConnected && visible(open[open.length - 1].popup))) {
            const { opener } = open.pop();
            if (opener?.isConnected && (document.activeElement === document.body || !document.activeElement)) {
                opener.focus({ preventScroll: true });
            }
        }

        const popup = topPopup();
        if (popup && !open.some((o) => o.popup === popup)) {
            open.push({ popup, opener: document.activeElement });
            (popup.querySelector('[data-autofocus]') ?? popup).focus();
        }
    }).observe(document.body, { childList: true, subtree: true });
})();

// Selects the text in the currently focused field. Called from Blazor (System Updates → copy URL)
// as a named function rather than eval(), which the app's CSP (script-src 'self') forbids.
window.selectActiveElement = function () {
    const el = document.activeElement;
    if (el && typeof el.select === 'function') {
        el.select();
    }
};
