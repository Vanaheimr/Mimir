import './styles/app.scss';

// FontAwesome: the CSS ends up in the extracted stylesheet, the referenced
// font files become hashed assets below /assets/.
import '@fortawesome/fontawesome-free/css/fontawesome.css';
import '@fortawesome/fontawesome-free/css/solid.css';
import '@fortawesome/fontawesome-free/css/regular.css';

import { config } from './config.ts';
import { html, must, render } from './html.ts';
import { Router, type Page } from './router.ts';
import { session, signInURL } from './session.ts';
import { attachUploadPanel, uploadsPending } from './uploads.ts';

import { filesPage }    from './pages/files.ts';
import { notFoundPage } from './pages/notFound.ts';
import { sharedPage }   from './pages/shared.ts';
import { sharesPage }   from './pages/shares.ts';
import { signInPage }   from './pages/signIn.ts';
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
        { path: '/s/:token',          page: sharedPage },
        { path: '/s/:token/*',        page: sharedPage }
    ],
    outlet:       must<HTMLElement>(root, '#page'),
    notFound:     notFoundPage,
    titleSuffix:  ` · ${config.serverName}`
});


// Who is signed in, and signing out - top right.
const user = must<HTMLElement>(root, '.user');

session.subscribe(current => {

    user.hidden = current === null;

    if (current === null) {
        user.replaceChildren();
        return;
    }

    render(user, html`
        <a class="nav-link" href="/shares" title="The links you shared"><i class="fa-solid fa-share-nodes" aria-hidden="true"></i> Shared links</a>
        <span class="user-name" title="${current.login}${current.groups.length > 0 ? ' - in ' + current.groups.join(', ') : ''}">
            <i class="fa-solid fa-user" aria-hidden="true"></i> ${current.login}
        </span>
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
