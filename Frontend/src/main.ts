import './styles/app.scss';

// FontAwesome: the CSS ends up in the extracted stylesheet, the referenced
// font files become hashed assets below /assets/.
import '@fortawesome/fontawesome-free/css/fontawesome.css';
import '@fortawesome/fontawesome-free/css/solid.css';

import { config } from './config';
import { html, must, render } from './html';
import { Router } from './router';

import { homePage }     from './pages/home';
import { notFoundPage } from './pages/notFound';


const root = document.getElementById('app');

if (root === null)
    throw new Error("The '#app' element is missing!");

render(root, html`
    <header class="topbar">
        <a class="brand" href="/">
            <i class="fa-solid fa-box-archive" aria-hidden="true"></i>
            <span>${config.serverName}</span>
        </a>
        ${config.devMode ? html`<span class="dev-badge" title="The frontend is served from disk">dev</span>` : ''}
    </header>
    <main id="page" class="page"></main>
`);

const router = new Router({
    routes: [
        { path: '/', page: homePage }
    ],
    outlet:       must<HTMLElement>(root, '#page'),
    notFound:     notFoundPage,
    titleSuffix:  ` · ${config.serverName}`
});

router.start();
