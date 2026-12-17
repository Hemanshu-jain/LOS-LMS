// The WhatsApp button next to a PDF. navigator.share must run while the click still counts as a user action (about 5 seconds in
// Chrome and Edge), so the file is fetched as soon as the button is pointed at or focused, and the handler lives here, not in C#.
window.losShare = {
    bind: function (button, page) {
        if (!button || button.dataset.bound) { return; }
        button.dataset.bound = '1';

        const probe = new File(['%PDF-'], 'probe.pdf', { type: 'application/pdf' });
        const canShare = !!(navigator.canShare && navigator.canShare({ files: [probe] }));
        let file = null, fetchedAt = 0, loading = null;

        const load = () => {
            // Short-lived on purpose: a regenerated document keeps its name, so an old copy must not linger.
            if (file && Date.now() - fetchedAt < 15000) { return Promise.resolve(file); }
            loading ??= page.invokeMethodAsync('FetchForShareAsync')
                .then(r => {
                    file = r ? new File([r.bytes], r.fileName, { type: 'application/pdf' }) : null;
                    fetchedAt = Date.now();
                    return file;
                })
                .finally(() => { loading = null; });
            return loading;
        };
        const report = (outcome, name) => page.invokeMethodAsync('ShareDoneAsync', outcome, name || '');

        if (canShare) {
            for (const e of ['pointerenter', 'focus']) { button.addEventListener(e, () => { load(); }); }
        }

        button.addEventListener('click', async () => {
            const text = button.dataset.text || '';
            // The share window cannot pick the chat, so the borrower's number goes on the clipboard. Not awaited: a slow or
            // refused copy must neither hold up the share nor use up the click.
            if (button.dataset.number) {
                navigator.clipboard?.writeText('+' + button.dataset.number)
                    .then(() => page.invokeMethodAsync('NumberCopiedAsync'))
                    .catch(() => { });
            }
            if (!canShare) {
                // Opened first, while the click still allows a new tab.
                window.open('https://wa.me/' + (button.dataset.number || '') + '?text=' + encodeURIComponent(text), '_blank', 'noopener');
                const f = await load();
                if (!f) { return report('missing'); }
                const url = URL.createObjectURL(f);
                const link = Object.assign(document.createElement('a'), { href: url, download: f.name });
                document.body.appendChild(link);
                link.click();
                link.remove();
                URL.revokeObjectURL(url);
                return report('downloaded', f.name);
            }

            const f = await load();
            if (!f) { return report('missing'); }
            try {
                await navigator.share({ files: [f], text: text });
                await report('shared', f.name);
            } catch (e) {
                if (e.name === 'AbortError') { return; } // the share window was closed
                await report(e.name === 'NotAllowedError' ? 'again' : 'failed', f.name);
            }
        });
    }
};
