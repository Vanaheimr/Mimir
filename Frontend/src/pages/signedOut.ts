import { ApiError } from '../api/client.ts';
import type { PageContext } from '../router.ts';
import { session, signInURL } from '../session.ts';

/** Whether the error says that the session is over - then to the sign-in page, and back here afterwards. */
export function signedOut(context: PageContext, error: unknown): boolean {

    if (!(error instanceof ApiError && error.isUnauthorized))
        return false;

    session.ended();
    context.navigate(signInURL(context.url.pathname), true);

    return true;

}
