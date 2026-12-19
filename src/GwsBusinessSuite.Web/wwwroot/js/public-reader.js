// Public article reader enhancements (18-12-26, CSP-safe external script):
// 1) Top reading-progress bar
// 2) Auto-generated sticky Table of Contents with active heading scroll-spy
// 3) Fenced code block header bar (language pill + 1-click Copy button)
(() => {
    const body = document.querySelector('.blog-post-body');
    if (!body) return;

    // 1) Reading progress bar
    const progress = document.querySelector('.gws-read-progress-fill');
    if (progress) {
        const updateProgress = () => {
            const doc = document.documentElement;
            const total = Math.max(1, doc.scrollHeight - window.innerHeight);
            const pct = Math.min(100, Math.max(0, (window.scrollY / total) * 100));
            progress.style.width = pct.toFixed(1) + '%';
        };
        window.addEventListener('scroll', updateProgress, { passive: true });
        window.addEventListener('resize', updateProgress, { passive: true });
        updateProgress();
    }

    // 2) Auto-generated sticky Table of Contents + scroll-spy
    const tocList = document.querySelector('.gws-article-toc-list');
    const tocAside = document.querySelector('.gws-article-toc');
    if (tocList && tocAside) {
        const headings = Array.from(body.querySelectorAll('h2, h3'));
        if (headings.length >= 2) {
            const seen = new Set();
            const links = [];
            headings.forEach((h, idx) => {
                if (!h.id) {
                    const base = (h.textContent || 'section-' + (idx + 1))
                        .toLowerCase()
                        .replace(/[^a-z0-9\s-]/g, '')
                        .trim()
                        .replace(/\s+/g, '-')
                        .slice(0, 48) || ('section-' + (idx + 1));
                    let slug = base;
                    let n = 2;
                    while (seen.has(slug)) slug = base + '-' + (n++);
                    h.id = slug;
                }
                seen.add(h.id);

                const li = document.createElement('li');
                li.className = h.tagName === 'H3' ? 'gws-toc-sub' : 'gws-toc-top';
                const a = document.createElement('a');
                a.href = '#' + h.id;
                a.textContent = h.textContent || '';
                li.appendChild(a);
                tocList.appendChild(li);
                links.push({ heading: h, link: a });
            });
            tocAside.hidden = false;

            const onScrollSpy = () => {
                let active = links[0];
                const offset = 120;
                for (const item of links) {
                    if (item.heading.getBoundingClientRect().top <= offset) active = item;
                }
                links.forEach(item => item.link.classList.toggle('is-active', item === active));
            };
            window.addEventListener('scroll', onScrollSpy, { passive: true });
            onScrollSpy();
        }
    }

    // 3) Code block header + 1-click Copy button
    body.querySelectorAll('pre').forEach(pre => {
        if (pre.parentElement && pre.parentElement.classList.contains('gws-code-frame')) return;
        const code = pre.querySelector('code');
        const langMatch = code ? (code.className || '').match(/language-([a-z0-9#+-]+)/i) : null;
        const lang = langMatch ? langMatch[1].toUpperCase() : 'CODE';

        const frame = document.createElement('div');
        frame.className = 'gws-code-frame';

        const bar = document.createElement('div');
        bar.className = 'gws-code-bar';

        const badge = document.createElement('span');
        badge.className = 'gws-code-lang';
        badge.textContent = lang;

        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'gws-code-copy';
        btn.textContent = 'Copy';
        btn.addEventListener('click', async () => {
            const text = code ? code.textContent || '' : pre.textContent || '';
            try {
                await navigator.clipboard.writeText(text);
                btn.textContent = 'Copied';
                setTimeout(() => { btn.textContent = 'Copy'; }, 1600);
            } catch {
                btn.textContent = 'Copy failed';
                setTimeout(() => { btn.textContent = 'Copy'; }, 1600);
            }
        });

        bar.appendChild(badge);
        bar.appendChild(btn);
        pre.parentNode.insertBefore(frame, pre);
        frame.appendChild(bar);
        frame.appendChild(pre);
    });
})();
