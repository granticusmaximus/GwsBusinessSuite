const MaxBytes = 10 * 1024 * 1024;

function normalizePhone(value) {
    return value.replace(/[ .()\t-]/g, '');
}

export function countMatches(text, { email, username, phone }) {
    const mail = email.trim().toLowerCase();
    const user = username.trim().replace(/^@/, '').toLowerCase();
    const number = normalizePhone(phone.trim());
    if (mail && !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(mail)) throw new Error('Enter a complete email address.');
    if (user && !/^[\p{L}\p{N}_.-]{1,64}$/u.test(user)) throw new Error('Enter one username, without spaces.');
    if (number && !/^\+[1-9]\d{6,14}$/.test(number)) throw new Error('Enter a phone number with its international calling code.');
    if (!mail && !user && !number) throw new Error('Enter at least one identifier.');

    const counts = { email: 0, username: 0, phone: 0 };
    const lower = text.toLowerCase();
    if (mail) {
        for (const match of lower.matchAll(/[\p{L}\p{N}_.%+-]+@[\p{L}\p{N}-]+(?:\.[\p{L}\p{N}-]+)+/gu))
            if (match[0] === mail) counts.email++;
    }
    if (user) {
        for (const match of lower.matchAll(/[\p{L}\p{N}_.@-]+/gu))
            if (match[0].replace(/^@/, '') === user) counts.username++;
    }
    if (number) {
        for (const match of text.matchAll(/\+[1-9](?:[ .()\t-]{0,4}\d){6,14}(?![ .()\t-]{0,4}\d)/g))
            if (normalizePhone(match[0]) === number) counts.phone++;
    }
    return counts;
}

export function attach(form) {
    const fields = form.querySelector('fieldset');
    const output = form.querySelector('[data-result]');
    form.addEventListener('reset', () => { output.textContent = ''; });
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
            const counts = countMatches(await file.text(), identifiers);
            const result = Object.keys(counts).filter(name => identifiers[name].trim())
                .map(name => `${name}: ${counts[name]} matching occurrences`).join(' · ');
            output.textContent = result;
        } catch (error) {
            output.textContent = error instanceof Error ? error.message : 'The dataset could not be read.';
        } finally {
            fields.disabled = false;
        }
    });
    fields.disabled = false;
}
