import './styles/app.scss';

// FontAwesome: the CSS ends up in the extracted stylesheet, the referenced
// font files become hashed assets below /assets/.
import '@fortawesome/fontawesome-free/css/fontawesome.css';
import '@fortawesome/fontawesome-free/css/solid.css';
import '@fortawesome/fontawesome-free/css/regular.css';

import { changes } from './changes/feed.ts';
import { quotaShare, touchesHome } from './changes/logic.ts';
import { config } from './config.ts';
import { formatBytes } from './format.ts';
import { html, must, render } from './html.ts';
import { Router, type Page } from './router.ts';
import { session, signInURL } from './session.ts';
import { attachUploadPanel, uploadsPending } from './uploads.ts';

import { accountPage }  from './pages/account.ts';
import { adminPage }    from './pages/admin.ts';
import { filesPage }    from './pages/files.ts';
import { notFoundPage } from './pages/notFound.ts';
import { sharedPage }   from './pages/shared.ts';
import { sharesPage }   from './pages/shares.ts';
import { signInPage }   from './pages/signIn.ts';
import { trashPage }    from './pages/trash.ts';
import { isPublic }     from './shares/logic.ts';


const root = document.getElementById('app');

if (root === null)
    throw new Error("The '#app' element is missing!");

render(root, html`
    <header class="topbar">
        <a class="brand" href="/files">
            <i class="fa-solid fa-box-archive" aria-hidden="true"></i>
            <span>${config.serverName}</span>
        </a>
        ${config.devMode ? html`<span class="dev-badge" title="The frontend is served from disk">dev</span>` : ''}
        <div class="user" hidden></div>
    </header>
    <main id="page" class="page"></main>
    <aside class="uploads" aria-label="Uploads" hidden></aside>
`);

/** "/" has nothing of its own: the files are what there is. */
const startPage: Page = {
    title:   'Files',
    render:  ({ navigate }) => navigate('/files', true)
};

const router = new Router({
    routes: [
        { path: '/',         page: startPage  },
        { path: '/signin',   page: signInPage },
        { path: '/files',    page: filesPage  },
        { path: '/files/*',  page: filesPage  },
        { path: '/shares',   page: sharesPage },
        { path: '/trash',    page: trashPage  },
        { path: '/account',  page: accountPage },
        { path: '/admin',    page: adminPage  },
        { path: '/s/:token',          page: sharedPage },
        { path: '/s/:token/*',        page: sharedPage }
    ],
    outlet:       must<HTMLElement>(root, '#page'),
    notFound:     notFoundPage,
    titleSuffix:  ` · ${config.serverName}`
});


// Who is signed in, how much of its quota it uses, and signing out - top right.
const user = must<HTMLElement>(root, '.user');

let stopChanges:   (() => void) | null = null;
let quotaTimer:    ReturnType<typeof setTimeout> | null = null;

session.subscribe(current => {

    user.hidden = current === null;

    if (current === null) {
        stopChanges?.();
        stopChanges = null;
        user.replaceChildren();
        return;
    }

    // The quota moves with every change in /home - from this page or any
    // other client. Asked again a moment after the last one.
    stopChanges ??= changes.subscribe(changed => {
        if (session.current?.quota?.limit != null && changed.some(touchesHome)) {
            if (quotaTimer !== null)
                clearTimeout(quotaTimer);
            quotaTimer = setTimeout(() => { quotaTimer = null; void session.refresh().catch(() => null); }, 1000);
        }
    });

    const quota  = current.quota;
    const share  = quota?.limit != null ? quotaShare(quota.used, quota.limit) : null;

    render(user, html`
        ${quota?.limit != null && share !== null ? html`
            <span class="quota${share >= 1 ? ' full' : share >= 0.9 ? ' nearly-full' : ''}"
                  title="${formatBytes(quota.used)} of ${formatBytes(quota.limit)} used in /home${share >= 1 ? ' - full: nothing more fits' : ''}">
                <meter min="0" max="1" low="0.75" high="0.9" optimum="0" value="${Math.min(share, 1)}" aria-label="Quota used"></meter>
                <span class="quota-text">${formatBytes(quota.used)} / ${formatBytes(quota.limit)}</span>
            </span>` : ''}
        <a class="nav-link" href="/shares" title="The links you shared"><i class="fa-solid fa-share-nodes" aria-hidden="true"></i> Shared links</a>
        ${current.keepDays ? html`<a class="nav-link" href="/trash" title="What was removed"><i class="fa-solid fa-trash-can" aria-hidden="true"></i> Trash</a>` : ''}
        ${current.admin ? html`<a class="nav-link" href="/admin" title="Logins, shared folders and other servers"><i class="fa-solid fa-gear" aria-hidden="true"></i> Administration</a>` : ''}
        <a class="nav-link user-name" href="/account" title="${current.login}${current.groups.length > 0 ? ' - in ' + current.groups.join(', ') : ''}: password and passkeys">
            <i class="fa-solid fa-user" aria-hidden="true"></i> ${current.login}
        </a>
        <button type="button" class="button" data-action="signout">Sign out</button>
    `);

});

user.addEventListener('click', async event => {

    if (!(event.target as Element).closest('[data-action="signout"]'))
        return;

    try {
        await session.signOut();
    }
    finally {
        router.navigate('/signin', true);
    }

});


attachUploadPanel(must<HTMLElement>(root, '.uploads'));

// Leaving the page cancels what is still being uploaded; the browser asks
// first, in its own words.
window.addEventListener('beforeunload', event => {
    if (uploadsPending())
        event.preventDefault();
});


// Who is signed in, before the first page asks the server for anything
// else. Nobody: every page but the sign-in page and the pages of links
// needs somebody.
void session.refresh().
         catch(() => null).
         then(current => {

             // Only the address: start() draws the page, once.
             if (current === null && !isPublic(location.pathname))
                 history.replaceState(null, '', signInURL(location.pathname + location.search));

             router.start();

         });
