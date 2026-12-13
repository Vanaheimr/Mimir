// Runtime configuration, read from <meta> tags in index.html so that no
// inline script is needed (keeps the Content-Security-Policy strict). The
// {{placeholders}} in those tags are filled in by the C# server.

function meta(name: string): string | undefined {

    const value = document.querySelector<HTMLMetaElement>(`meta[name="${name}"]`)?.content;

    // Still a placeholder: the page was opened without the server in front
    // of it, e.g. straight from dist/.
    return value !== undefined && !value.startsWith('{{')
               ? value
               : undefined;

}

export const config = {
    apiBase:          meta('api-base')         ?? '/api/v1',
    frontendVersion:  meta('frontend-version') ?? '?',
    serverName:       meta('server-name')      ?? 'Mimir',
    serverVersion:    meta('server-version')   ?? '?',
    /** True when the server serves the frontend from disk (--frontend). */
    devMode:          meta('dev-mode') === 'true'
};
