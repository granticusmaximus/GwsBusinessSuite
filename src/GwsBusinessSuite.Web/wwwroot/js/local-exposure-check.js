const MaxBytes = 10 * 1024 * 1024;
const MaxLines = 100;

function normalizePhone(value) {
    return value.replace(/[ .()\t-]/g, '');
}

export function findMatches(text, { email, username, phone }) {
    const mail = email.trim().toLowerCase();
    const user = username.trim().replace(/^@/, '').toLowerCase();
    const number = normalizePhone(phone.trim());
    if (mail && !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(mail)) throw new Error('Enter a complete email address.');
    if (user && !/^[\p{L}\p{N}_.-]{1,64}$/u.test(user)) throw new Error('Enter one username, without spaces.');
    if (number && !/^\+[1-9]\d{6,14}$/.test(number)) throw new Error('Enter a phone number with its international calling code.');
    if (!mail && !user && !number) throw new Error('Enter at least one identifier.');

    function scan(pattern, matches) {
        const result = { count: 0, lines: [], truncated: false };
        const breaks = /\r\n|\r|\n/g;
        let nextBreak = breaks.exec(text);
        let line = 1;
        for (const match of text.matchAll(pattern)) {
            if (!matches(match[0])) continue;
            result.count++;
            if (result.truncated) continue;
            while (nextBreak && nextBreak.index < match.index) {
                line++;
                nextBreak = breaks.exec(text);
            }
            if (result.lines.at(-1) === line) continue;
            if (result.lines.length === MaxLines) result.truncated = true;
            else result.lines.push(line);
        }
        return result;
    }

    return {
        email: mail ? scan(/[\p{L}\p{N}_.%+-]+@[\p{L}\p{N}-]+(?:\.[\p{L}\p{N}-]+)+/gu,
            value => value.toLowerCase() === mail) : null,
        username: user ? scan(/[\p{L}\p{N}_.@-]+/gu,
            value => value.replace(/^@/, '').toLowerCase() === user) : null,
        phone: number ? scan(/\+[1-9](?:[ .()\t-]{0,4}\d){6,14}(?![ .()\t-]{0,4}\d)/g,
            value => normalizePhone(value) === number) : null
    };
}

export function attach(form) {
    const fields = form.querySelector('fieldset');
    const output = form.querySelector('[data-result]');
    form.addEventListener('reset', () => { output.textContent = ''; });
    form.addEventListener('input', () => { output.textContent = ''; });
    form.addEventListener('submit', async event => {
        event.preventDefault();
        if (!form.elements.confirmed.checked) return;
        const file = form.elements.dataset.files[0];
        if (!file || file.size > MaxBytes) {
            output.textContent = 'Choose a local text, CSV, or JSON file up to 10 MB.';
            return;
        }
        const identifiers = Object.fromEntries(['email', 'username', 'phone'].map(name => [name, form.elements[name].value]));
        fields.disabled = true;
        output.textContent = 'Checking the file…';
        try {
            const matches = findMatches(await file.text(), identifiers);
            const result = Object.entries(matches).filter(([, match]) => match)
                .map(([name, match]) => {
                    const locations = match.lines.length ? ` (lines: ${match.lines.join(', ')}${match.truncated ? ', …' : ''})` : '';
                    return `${name}: ${match.count} matching occurrence${match.count === 1 ? '' : 's'}${locations}`;
                }).join(' · ');
            output.textContent = result;
        } catch (error) {
            output.textContent = error instanceof Error ? error.message : 'The dataset could not be read.';
        } finally {
            fields.disabled = false;
        }
    });
    fields.disabled = false;
}
