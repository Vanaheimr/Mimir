import { config } from '../config';
import { encodePath } from './paths';

/** What GET /api/v1/status answers: who the server is, asked before anybody signed in. */
export interface ServerStatus {
    service:    string;
    version:    string;
    hermod:     string | null;
    startedAt:  string;
    timestamp:  string;
}

/** Who is signed in: GET /api/v1/session. */
export interface SessionInfo {
    login:     string;
    groups:    string[];
    /** "session" for this browser's cookie; "basic" for HTTP Basic. */
    via:       'session' | 'basic';
    /** When the session ends unless it is used before. */
    expires?:  string;
}

/** What is at a path of the virtual file system. */
export interface Entry {
    name:       string;
    path:       string;
    /**
     * file and directory are what is on a disk; home is the login's own
     * directory, mount a shared one, virtual a directory the server makes
     * up above the mounts.
     */
    type:       'file' | 'directory' | 'home' | 'mount' | 'virtual';
    modified:   string;
    canWrite:   boolean;
    canRemove:  boolean;
    /** Files only. */
    size?:      number;
    /** Files only: what If-Match and If-None-Match compare. */
    etag?:      string;
}

/** GET /api/v1/list/{path}: the entry, and for a directory what is in it. */
export interface Listing {
    path:      string;
    entry:     Entry;
    entries?:  Entry[];
}

/** A request the server answered with something other than 2xx. */
export class ApiError extends Error {

    constructor(public readonly status:  number,
                /** The server's name for it: NotFound, AccessDenied, AlreadyExists, ... */
                public readonly code:    string,
                message:                 string) {
        super(message);
        this.name = 'ApiError';
    }

    get isUnauthorized(): boolean {
        return this.status === 401;
    }

}

async function request<T>(method: string, path: string, body?: BodyInit | null, headers: Record<string, string> = {}): Promise<T> {

    const response = await fetch(config.apiBase + path, {
        method,
        body,
        headers:      { 'Accept': 'application/json', ...headers },
        credentials:  'same-origin'
    });

    if (!response.ok) {

        let code     = String(response.status);
        let message  = `${response.status} ${response.statusText}`;

        try {
            const problem = await response.json() as { error?: string; message?: string };
            code     = problem.error   ?? code;
            message  = problem.message ?? message;
        }
        catch {
            // Not the server's JSON - a proxy's error page, say.
        }

        throw new ApiError(response.status, code, message);

    }

    return response.status === 204
               ? undefined as T
               : await response.json() as T;

}

function json(value: unknown): [string, Record<string, string>] {
    return [JSON.stringify(value), { 'Content-Type': 'application/json' }];
}

export const api = {

    status:        (): Promise<ServerStatus> =>
                       request('GET', '/status'),

    signIn:        (login: string, password: string): Promise<SessionInfo> =>
                       request('POST', '/session', ...json({ login, password })),

    session:       (): Promise<SessionInfo> =>
                       request('GET', '/session'),

    signOut:       (): Promise<void> =>
                       request('DELETE', '/session'),

    list:          (path: string): Promise<Listing> =>
                       request('GET', '/list' + encodePath(path)),

    /** Where a file is downloaded from - for a link, an <img>, a <video>. */
    fileURL:       (path: string, download = false): string =>
                       config.apiBase + '/files' + encodePath(path) + (download ? '?download' : ''),

    /** A file uploaded; over one that is there only with overwrite. */
    upload:        (path: string, content: Blob, overwrite = false): Promise<Entry> =>
                       request('PUT', '/files' + encodePath(path), content, overwrite ? {} : { 'If-None-Match': '*' }),

    createFolder:  (path: string): Promise<Entry> =>
                       request('POST', '/folders' + encodePath(path)),

    remove:        (path: string, recursive = false): Promise<void> =>
                       request('DELETE', '/files' + encodePath(path) + (recursive ? '?recursive' : '')),

    move:          (from: string, to: string, overwrite = false): Promise<Entry> =>
                       request('POST', '/move', ...json({ from, to, overwrite }))

};
