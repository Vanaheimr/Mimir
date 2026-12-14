// What a change on the server means for what the page shows: which folder
// has to be read again, and whether the quota may have moved. Pure
// functions, checked by "npm test".

import type { Change } from '../api/client.ts';
import { parentOf } from '../api/paths.ts';

/** Whether the path is the other one, or lies below it. */
export function isAtOrBelow(path: string, ancestor: string): boolean {
    return ancestor === '/'
               ? true
               : path === ancestor || path.startsWith(ancestor + '/');
}

/**
 * Whether a folder shown looks different after the change: something in it
 * came, went or changed, it was moved into or out of it - or the folder
 * itself, or one above it, was removed or moved away. A rescan touches
 * every folder.
 */
export function affects(folder: string, change: Change): boolean {

    if (change.type === 'rescan')
        return true;

    if (parentOf(change.path) === folder && change.path !== folder)
        return true;

    if (change.from !== undefined && parentOf(change.from) === folder && change.from !== folder)
        return true;

    // The folder itself, or one above it: removed, or moved away.
    if ((change.type === 'removed' || change.type === 'moved') && isAtOrBelow(folder, change.from ?? change.path))
        return true;

    return false;

}

/**
 * Whether the change may have changed how much the login keeps in its
 * private directory.
 */
export function touchesHome(change: Change): boolean {

    return change.type === 'rescan' ||
           isAtOrBelow(change.path, '/home') ||
           (change.from !== undefined && isAtOrBelow(change.from, '/home'));

}

/** How full a quota is, from 0 to 1 - more than 1 where a quota was made smaller than what is kept. */
export function quotaShare(used: number, limit: number): number {
    return limit > 0 ? used / limit : (used > 0 ? Infinity : 1);
}

/**
 * Why a new file of this size cannot go to the path, where the quota known
 * last says so - null where it may. Asked before an upload: the server
 * refuses one that does not fit before it has read the body, and a browser
 * still sending sees a broken connection rather than the answer. A file
 * that replaces another is left to the server, which knows what it frees.
 */
export function quotaRefusal(path: string, size: number, quota: { limit: number | null; used: number } | undefined,
                             format: (bytes: number) => string): string | null {

    if (quota?.limit == null || !isAtOrBelow(path, '/home'))
        return null;

    const free = Math.max(0, quota.limit - quota.used);

    return size > free
               ? `It does not fit: ${format(free)} of your ${format(quota.limit)} in /home are free, and this has ${format(size)}.`
               : null;

}
