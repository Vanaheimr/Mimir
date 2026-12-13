// Where signing in starts and where it goes afterwards. Pure, so that
// "npm test" can check that a link cannot send anybody off this site.

/** The sign-in page, coming back to the given page afterwards. */
export function signInURL(next: string): string {
    return next === '/' || next.startsWith('/signin')
               ? '/signin'
               : '/signin?next=' + encodeURIComponent(next);
}

/**
 * Where the sign-in page goes once signed in: the page it was sent from, if
 * that is a page of this site - never somewhere a link chose for it.
 */
export function afterSignIn(next: string | null): string {
    return next !== null && next.startsWith('/') && !next.startsWith('//') && !next.startsWith('/\\') && !next.startsWith('/signin')
               ? next
               : '/files';
}
