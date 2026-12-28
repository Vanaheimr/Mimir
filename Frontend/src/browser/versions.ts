// The old versions of a file: downloaded, or made the file again - on the
// browser's own <dialog>, like the other questions.

import { api, ApiError, type Entry } from '../api/client.ts';
import { formatAge, formatBytes } from '../format.ts';
import { html, must, render } from '../html.ts';

/**
 * The dialog of the old versions. Resolves once it is closed: true when one
 * of them became the file; rejects with a 401 ApiError when the session
 * ended meanwhile.
 */
export async function versionsDialog(entry: Entry): Promise<boolean> {

    const { versions, keepDays } = await api.versions(entry.path);

    return await new Promise((resolve, reject) => {

        const dialog = document.createElement('dialog');
        dialog.className = 'dialog wide';

        let restored = false;

        render(dialog as unknown as HTMLElement, html`
            <form class="dialog-form" method="dialog">
                <h2>Old versions of ${entry.name}</h2>
                ${versions.length === 0
                      ? html`<p>There are none. ${keepDays > 0
                                 ? `When this file is replaced by another version through this server, the old one stays here for ${keepDays} day${keepDays === 1 ? '' : 's'}.`
                                 : 'This server keeps none.'}</p>`
                      : html`
                            <p class="muted">Kept for ${keepDays} day${keepDays === 1 ? '' : 's'}. Bringing one back makes what the file is now an old version.</p>
                            <ul class="versions">
                                ${versions.map(version => html`
                                    <li>
                                        <span class="version-what">
                                            <strong title="${new Date(version.modified).toLocaleString()}">${new Date(version.modified).toLocaleString()}</strong>
                                            <small class="muted">${formatBytes(version.size)} · replaced ${formatAge(new Date(version.until))}${version.by !== null ? ` by ${version.by}` : ''}</small>
                                        </span>
                                        <a class="icon-button" href="${api.versionURL(entry.path, version.id)}" download="${entry.name}" title="Download" aria-label="Download this version"><i class="fa-solid fa-download" aria-hidden="true"></i></a>
                                        ${version.canRestore ? html`<button type="button" class="button" data-id="${version.id}">Bring back</button>` : ''}
                                    </li>`)}
                            </ul>`}
                <div class="error-box" role="alert" hidden></div>
                <div class="dialog-buttons">
                    <button type="submit" class="button">Close</button>
                </div>
            </form>
        `);

        const problem = must<HTMLElement>(dialog, '.error-box');

        dialog.addEventListener('click', async event => {

            const button = (event.target as Element).closest<HTMLButtonElement>('button[data-id]');

            if (!button)
                return;

            button.disabled = true;

            try
            {
                await api.restoreVersion(entry.path, button.dataset['id']!);
                restored = true;
                dialog.close();
            }
            catch (error)
            {

                if (error instanceof ApiError && error.isUnauthorized) {
                    reject(error);
                    dialog.close();
                    return;
                }

                problem.textContent  = error instanceof Error ? error.message : String(error);
                problem.hidden       = false;
                button.disabled      = false;

            }

        });

        dialog.addEventListener('close', () => {
            dialog.remove();
            resolve(restored);
        });

        document.body.appendChild(dialog);
        dialog.showModal();

    });

}
