import { api, ApiError } from '../api/client.ts';
import { config } from '../config.ts';
import { html, must, render } from '../html.ts';
import { canUsePasskeys, signInWithPasskey } from '../passkeys/passkeys.ts';
import type { Page } from '../router.ts';
import { afterSignIn, session } from '../session.ts';

// Signing in: login and password for a session cookie. A browser that has
// one already goes on at once.

export const signInPage: Page = {

    title: 'Sign in',

    async render({ root, url, navigate }) {

        const next = afterSignIn(url.searchParams.get('next'));

        if (session.current !== null || (!session.asked && await session.refresh().catch(() => null) !== null)) {
            navigate(next, true);
            return;
        }

        render(root, html`
            <section class="card signin">
                <h1><i class="fa-solid fa-box-archive" aria-hidden="true"></i> ${config.serverName}</h1>
                <form class="signin-form" novalidate>
                    <label class="field">
                        <span>Login</span>
                        <input name="login" type="text" autocomplete="username" autocapitalize="none" spellcheck="false" required autofocus />
                    </label>
                    <label class="field">
                        <span>Password</span>
                        <input name="password" type="password" autocomplete="current-password" required />
                    </label>
                    <div class="error-box" role="alert" hidden></div>
                    <button type="submit" class="button primary wide">Sign in</button>
                    <button type="button" class="button wide passkey" hidden><i class="fa-solid fa-key" aria-hidden="true"></i> Sign in with a passkey</button>
                </form>
                <p class="muted small server-version"></p>
            </section>
        `);

        const form      = must<HTMLFormElement>(root, 'form');
        const login     = must<HTMLInputElement>(form, 'input[name="login"]');
        const password  = must<HTMLInputElement>(form, 'input[name="password"]');
        const problem   = must<HTMLElement>(form, '.error-box');
        const button    = must<HTMLButtonElement>(form, 'button[type="submit"]');

        login.focus();

        const show = (message: string | null): void => {
            problem.textContent  = message ?? '';
            problem.hidden       = message === null;
        };

        form.addEventListener('submit', async event => {

            event.preventDefault();

            if (login.value.trim() === '' || password.value === '') {
                show('Login and password, please.');
                (login.value.trim() === '' ? login : password).focus();
                return;
            }

            button.disabled = true;
            show(null);

            try
            {
                await session.signIn(login.value.trim(), password.value);
                navigate(next, true);
            }
            catch (error)
            {

                show(error instanceof ApiError
                         ? error.message
                         : 'The server did not answer. Is it running?');

                password.value = '';
                password.focus();

            }
            finally
            {
                button.disabled = false;
            }

        });

        const passkey = must<HTMLButtonElement>(form, '.passkey');

        passkey.addEventListener('click', async () => {

            passkey.disabled = true;
            show(null);

            try
            {

                const info = await signInWithPasskey();

                if (info !== null) {
                    session.began(info);
                    navigate(next, true);
                }

            }
            catch (error)
            {
                show(error instanceof Error ? error.message : String(error));
            }
            finally
            {
                passkey.disabled = false;
            }

        });

        // Who answers, below the form - nice to know, not worth waiting for.
        api.status().
            then(status => {
                passkey.hidden = status.passkeys !== true || !canUsePasskeys();
                must<HTMLElement>(root, '.server-version').textContent =
                    `Mimir v${status.version}${status.hermod ? ` on Hermod v${status.hermod}` : ''} · frontend v${config.frontendVersion}`;
            }).
            catch(() => { /* the form works without it */ });

    }

};
