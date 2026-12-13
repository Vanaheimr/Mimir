import { api } from '../api/client';
import { config } from '../config';
import { formatAge } from '../format';
import { html, render } from '../html';
import type { Page } from '../router';

// The first page: who the server is, asked of its JSON API. The sign-in and
// the file browser take its place in the next steps of the work plan.

export const homePage: Page = {

    title: 'Start',

    async render({ root }) {

        render(root, html`
            <section class="card">
                <h1>${config.serverName}</h1>
                <p class="muted">Asking the server who it is …</p>
            </section>
        `);

        try
        {

            const status   = await api.status();
            const started  = new Date(status.startedAt);

            render(root, html`
                <section class="card">
                    <h1>${status.service}</h1>
                    <p>The file server is up. Signing in and browsing the files come next.</p>
                    <dl class="facts">
                        <dt>Server</dt>    <dd>Mimir v${status.version}${status.hermod ? html` on Hermod v${status.hermod}` : ''}</dd>
                        <dt>Running</dt>   <dd title="${started.toLocaleString()}">since ${formatAge(started)}</dd>
                        <dt>Frontend</dt>  <dd>v${config.frontendVersion}</dd>
                    </dl>
                </section>
            `);

        }
        catch (error)
        {

            const message = error instanceof Error ? error.message : String(error);

            render(root, html`
                <section class="card">
                    <h1>${config.serverName}</h1>
                    <div class="error-box">The server did not answer: ${message}</div>
                </section>
            `);

        }

    }

};
