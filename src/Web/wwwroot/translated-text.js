// Keeps the page working while the browser translates it (#2399). A page translator (Chrome's) takes a text out of the page and puts a <font> with the translation in its place.
// Blazor still holds the text it drew: removing it, or drawing something before it, then fails ("Cannot read properties of null (reading 'removeChild')") and the page stops reacting.
// So the text goes back into the page, empty, right before its translation, and leaves together with it. A text the website changes is shown as the website wrote it: the translator does not translate it again,
// but without this the old translation would stay.
(function () {
    const held = new Map();    // a translation's <font> -> the texts it stands for, [node, its text]
    const fontOf = new Map();  // such a text -> its <font>

    /** Takes the translation away and shows its texts again, but not `changed`: the website has just written that one. */
    function release(font, changed) {
        for (const [text, data] of held.get(font)) {
            fontOf.delete(text);
            if (text !== changed) text.data = data;
        }
        held.delete(font);
        font.remove();
    }

    function hold(text, font) {
        if (!held.has(font)) held.set(font, []);
        held.get(font).push([text, text.data]);
        fontOf.set(text, font);
        text.data = '';
        font.before(text);
    }

    const observer = new MutationObserver(records => {
        // only a translation that came in the same turn took the text's place: an older one beside a text that Blazor removes is another text's
        const fresh = new Set(records.flatMap(r => [...r.addedNodes]).filter(n => n.nodeName === 'FONT'));
        for (const r of records) {
            if (r.type === 'characterData') {
                if (fontOf.has(r.target)) release(fontOf.get(r.target), r.target);
                continue;
            }
            for (const node of r.removedNodes) {
                if (node.isConnected) continue;
                if (held.has(node)) release(node);  // the translation was taken back
                else if (fontOf.has(node)) release(fontOf.get(node));  // Blazor removed the text
                else if (node.nodeType === Node.TEXT_NODE && node.data.trim()) {
                    const font = [...r.addedNodes, r.previousSibling, r.nextSibling].find(n => fresh.has(n) && n.isConnected);
                    if (font) hold(node, font);
                }
                else if (held.size && node.nodeType === Node.ELEMENT_NODE)  // a whole part of the page went: forget its texts
                    for (const font of node.querySelectorAll('font')) if (held.has(font)) release(font);
            }
        }
        observer.takeRecords();  // the changes made here are no change by the website
    });
    observer.observe(document.body, { childList: true, characterData: true, subtree: true });
})();
