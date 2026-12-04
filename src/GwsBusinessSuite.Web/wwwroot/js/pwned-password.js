// Pwned Passwords check by k-anonymity (04-12-26, Threat Intelligence > My exposure). Runs only in
// the browser: the password is read from the field, hashed with SHA-1 here, and only the first five
// hex characters of the hash are sent to api.pwnedpasswords.com. The full hash and the password
// never leave this page, and the field is cleared afterwards.
export async function check(input) {
    const password = input?.value ?? "";
    if (!password) return -1;
    const bytes = new TextEncoder().encode(password);
    const digest = await crypto.subtle.digest("SHA-1", bytes);
    const hash = Array.from(new Uint8Array(digest)).map(b => b.toString(16).padStart(2, "0")).join("").toUpperCase();
    input.value = "";
    const prefix = hash.slice(0, 5), suffix = hash.slice(5);
    // Add-Padding makes every answer about the same size, so the prefix's popularity can't be read off the traffic.
    const response = await fetch(`https://api.pwnedpasswords.com/range/${prefix}`, { headers: { "Add-Padding": "true" } });
    if (!response.ok) throw new Error(`Pwned Passwords answered ${response.status}`);
    for (const line of (await response.text()).split("\n")) {
        const [candidate, count] = line.trim().split(":");
        if (candidate === suffix) return parseInt(count, 10) || 0;
    }
    return 0;
}
