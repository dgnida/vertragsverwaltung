// Vertragsverwaltung – Drag & Drop, Strg+V (Screenshots) und Hilfsfunktionen
window.qhd = {
    initDropZone: function (el, dotnet, handlePaste) {
        if (!el || el._qhdInit) return;
        el._qhdInit = true;
        const stamp = () => new Date().toISOString().replace(/[-:T]/g, '').slice(0, 14);
        const send = async (file, pasted) => {
            let name = file.name;
            if (pasted || !name || name === 'image.png') {
                const ext = (file.type && file.type.split('/')[1]) || 'png';
                name = 'Screenshot_' + stamp() + '.' + ext;
            }
            try {
                await dotnet.invokeMethodAsync('OnUploadStart', name);
                const buf = new Uint8Array(await file.arrayBuffer());
                await dotnet.invokeMethodAsync('OnFileFromJs', name, file.type || 'application/octet-stream', buf);
            }
            catch (err) { console.error('qhd upload failed', err); }
        };
        // Dateiauswahl-Button (input.qhd-pick innerhalb der Zone)
        el.addEventListener('change', e => {
            const inp = e.target;
            if (!inp || !inp.classList || !inp.classList.contains('qhd-pick') || inp.closest('.qhd-drop') !== el) return;
            const files = [...(inp.files || [])];
            inp.value = '';
            files.forEach(f => send(f, false));
        });
        if (handlePaste) {
            // Capture-Phase: Bilder landen als Anhang, NICHT im Editor-Text
            el.addEventListener('paste', e => {
                const files = [...(e.clipboardData?.items || [])].filter(i => i.kind === 'file').map(i => i.getAsFile()).filter(f => f);
                if (!files.length) return;
                e.preventDefault(); e.stopPropagation();
                files.forEach(f => send(f, true));
            }, true);
        }
        el.addEventListener('dragover', e => {
            if (e.dataTransfer && [...e.dataTransfer.types].includes('Files')) { e.preventDefault(); e.stopPropagation(); el.classList.add('qhd-drag'); }
        }, true);
        el.addEventListener('dragleave', e => { if (!el.contains(e.relatedTarget)) el.classList.remove('qhd-drag'); }, true);
        el.addEventListener('drop', e => {
            el.classList.remove('qhd-drag');
            const files = [...(e.dataTransfer?.files || [])];
            if (!files.length) return;
            e.preventDefault(); e.stopPropagation();
            files.forEach(f => send(f, false));
        }, true);
    },
    open: function (url) { window.location.href = url; },
    scrollBottom: function (el) { if (el) el.scrollTop = el.scrollHeight; }
};

// Dunkelmodus: Klasse qhd-dark auf <html>, abgeleitet vom geladenen Radzen-Theme (…-dark…css).
window.qhd.setDark = function (dark) { document.documentElement.classList.toggle('qhd-dark', !!dark); };
(function () {
    const detect = () => {
        const dark = Array.from(document.querySelectorAll('link[rel="stylesheet"]'))
            .some(l => /\/css\/[^\/?]*dark[^\/?]*\.css/i.test(l.href || ''));
        window.qhd.setDark(dark);
    };
    detect();
    new MutationObserver(detect).observe(document.head, { childList: true, subtree: true, attributes: true, attributeFilter: ['href'] });
})();
