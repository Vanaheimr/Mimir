// What the pages of links decide without a browser: which URL shows which
// link and which folder below it, the full address of a link, and when a
// choice of "7 days" ends. Pure functions, checked by "npm test".

import { encodePath } from '../api/paths.ts';


/** The route the page of every link is shown below. */
export const sharedRoot = '/s';

/** The page of a link, or of a folder below it: "/s/<token>", "/s/<token>/a%20b". */
export function sharedURL(token: string, path = '/'): string {
    return sharedRoot + '/' + encodeURIComponent(token) + encodePath(path);
}

/**
 * The link and the folder below it that a page URL shows - the pathname as
 * the browser has it, still percent-encoded. Null for a URL that is no
 * link's, or does not decode.
 */
export function pathFromSharedURL(pathname: string): { token: string; path: string } | null {

    if (!pathname.startsWith(sharedRoot + '/'))
        return null;

    const segments = pathname.slice(sharedRoot.length + 1).
                              split('/').
                              filter(segment => segment.length > 0);

    if (segments.length === 0)
        return null;

    try
    {
        return {
            token:  decodeURIComponent(segments[0]!),
            path:   '/' + segments.slice(1).map(segment => decodeURIComponent(segment)).join('/')
        };
    }
    catch
    {
        return null;
    }

}

/** Whether a page URL is one a visitor without a login may see. */
export function isPublic(pathname: string): boolean {
    return pathname === '/signin' || pathFromSharedURL(pathname) !== null;
}

/** The address of a link to give away: this server's origin and its page. */
export function linkAddress(origin: string, link: string): string {
    return origin.replace(/\/+$/, '') + link;
}

/** How long a new link lasts, as the dialog offers it; null for ever. */
export type Lifetime = '1' | '7' | '30' | '';

export const lifetimes: { value: Lifetime; label: string }[] = [
    { value: '7',  label: '7 days' },
    { value: '1',  label: '1 day' },
    { value: '30', label: '30 days' },
    { value: '',   label: 'Until taken back' }
];

/** How much a letter box takes, as the dialog offers it, in bytes; "" for as much as there is room for. */
export const letterBoxSizes: { value: string; label: string }[] = [
    { value: String(10  * 1024 ** 3), label: '10 GiB' },
    { value: String(1   * 1024 ** 3), label: '1 GiB' },
    { value: String(100 * 1024 ** 3), label: '100 GiB' },
    { value: '',                      label: 'As much as there is room for' }
];

/** When a link made now ends: an ISO date, or null for never. */
export function expiryOf(lifetime: Lifetime, now: Date = new Date()): string | null {
    return lifetime === ''
               ? null
               : new Date(now.getTime() + Number(lifetime) * 24 * 60 * 60 * 1000).toISOString();
}

/** When a link ends, as a person reads it: "never", "expired", "in 3 days", "2026-12-31". */
export function formatExpiry(expires: string | null, now: Date = new Date()): string {

    if (expires === null)
        return 'never';

    const then  = new Date(expires);
    const hours = (then.getTime() - now.getTime()) / (60 * 60 * 1000);

    if (hours <= 0)
        return 'expired';

    if (hours < 24)
        return Math.round(hours) <= 1 ? 'within the hour' : `in ${Math.round(hours)} hours`;

    const days = Math.round(hours / 24);

    return days < 30
               ? (days === 1 ? 'tomorrow' : `in ${days} days`)
               : then.toISOString().slice(0, 10);

}
