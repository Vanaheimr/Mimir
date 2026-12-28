// What the administration decides without a browser: how sizes and groups
// are typed, and how grants are read. Pure functions, checked by "npm test".

import type { AdminPeer, Grant } from '../api/client.ts';

const units: Record<string, number> = { '': 1, k: 1024, m: 1024 ** 2, g: 1024 ** 3, t: 1024 ** 4 };

/**
 * A size as a person types it - "500M", "1.5 GiB", "2000" - in bytes; null
 * for nothing typed, undefined for what is no size.
 */
export function parseSize(text: string): number | null | undefined {

    const trimmed = text.trim();

    if (trimmed === '')
        return null;

    const match = /^(\d+(?:[.,]\d+)?)\s*([kmgt]?)(?:i?b)?$/i.exec(trimmed);

    return match
               ? Math.round(Number(match[1]!.replace(',', '.')) * units[match[2]!.toLowerCase()]!)
               : undefined;

}

/** A size to be typed over: the shortest text that means exactly it. */
export function sizeText(bytes: number | null): string {

    if (bytes === null)
        return '';

    for (const [unit, factor] of Object.entries(units).reverse())
        if (bytes >= factor && bytes % factor === 0)
            return `${bytes / factor}${unit.toUpperCase()}`;

    return String(bytes);

}

/** Groups as they are typed: "family, @admins"; each once, without the '@'. */
export function parseGroups(text: string): string[] {
    return [...new Set(text.split(/[\s,;]+/).map(group => group.replace(/^@/, '')).filter(group => group !== ''))];
}

/** Who may do what, in a few words: "alice, @family; reads: everybody". */
export function describeGrants(grants: readonly Grant[]): string {

    const names  = (access: Grant['access']): string => grants.filter(grant => grant.access === access).map(grant => principalText(grant.principal)).join(', ');
    const write  = names('rw');
    const read   = names('r');

    return [ write !== '' ? `changes: ${write}` : '', read !== '' ? `reads: ${read}` : '' ].filter(part => part !== '').join('; ') || 'nobody yet';

}

export function principalText(principal: string): string {
    return principal === '*' ? 'everybody' : principal;
}

/** How another server is: whether it answered lately, and how far behind it is. */
export function peerState(peer: Pick<AdminPeer, 'behind' | 'lastContact' | 'lastError'>, now: Date = new Date()): 'new' | 'good' | 'behind' | 'away' {

    if (peer.lastError !== null)
        return 'away';

    if (peer.lastContact === null)
        return 'new';

    if (now.getTime() - Date.parse(peer.lastContact) > 10 * 60 * 1000)
        return 'away';

    return peer.behind > 0 ? 'behind' : 'good';

}
