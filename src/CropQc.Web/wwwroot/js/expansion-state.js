(function (root, factory) {
    const api = factory();
    if (typeof module === "object" && module.exports) module.exports = api;
    root.CropQcExpansionState = api;
    if (root.document) {
        try { api.restore(root.document, root.sessionStorage, root.location.href); } catch { /* Storage can be disabled. */ }
    }
})(typeof globalThis === "undefined" ? this : globalThis, function () {
    "use strict";
    const storageKey = "cropqc-refresh-expansions";
    const selector = "details[data-expansion-key]";

    // Capture only at an app-requested refresh, never on navigation or form submission.
    // Saving closed entries too preserves an operator's collapse of a default-open group.
    function capture(document, storage, url) {
        try {
            const sections = Array.from(document.querySelectorAll(selector));
            const states = sections.map(section => [section.dataset.expansionKey, section.open]);
            const focused = sections.find(section => section.querySelector("summary") === document.activeElement);
            storage.setItem(storageKey, JSON.stringify({ url, states, focus: focused?.dataset.expansionKey }));
        } catch { /* Refresh must still work when storage is unavailable. */ }
    }

    function restore(document, storage, url) {
        try {
            const saved = storage.getItem(storageKey);
            storage.removeItem(storageKey);
            if (!saved) return;
            const state = JSON.parse(saved);
            if (state.url !== url || !Array.isArray(state.states)) return;
            const states = new Map(state.states.filter(entry => Array.isArray(entry)
                && typeof entry[0] === "string" && typeof entry[1] === "boolean"));
            for (const section of document.querySelectorAll(selector)) {
                const key = section.dataset.expansionKey;
                if (states.has(key)) section.open = states.get(key);
                if (key === state.focus) section.querySelector("summary")?.focus({ preventScroll: true });
            }
        } catch { /* Invalid or unavailable browser storage never blocks the page. */ }
    }

    return { capture, restore };
});
