if (window.trustedTypes && window.DOMPurify) {
    const options = { ADD_ATTR: ['target'] };
    const tableParent = {
        tr: 'tbody',
        td: 'tr',
        th: 'tr',
        tbody: 'table',
        thead: 'table',
        tfoot: 'table',
        caption: 'table',
        colgroup: 'table',
        col: 'colgroup'
    };
    const wrapper = {
        table: ['<table>', '</table>'],
        tbody: ['<table><tbody>', '</tbody></table>'],
        tr: ['<table><tbody><tr>', '</tr></tbody></table>'],
        colgroup: ['<table><colgroup>', '</colgroup></table>']
    };
    const sanitize = (html) => {
        const parent = tableParent[/^\s*<([a-z]+)/i.exec(html)?.[1].toLowerCase()];
        if (!parent) return DOMPurify.sanitize(html, options);
        const [open, close] = wrapper[parent];
        return DOMPurify.sanitize(open + html + close, { ...options, RETURN_DOM: true }).querySelector(parent)
            .innerHTML;
    };
    trustedTypes.createPolicy('default', { createHTML: sanitize });
}
