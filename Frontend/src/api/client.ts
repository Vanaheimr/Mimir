import { config } from '../config';

/** What GET /api/v1/status answers: who the server is, asked before anybody signed in. */
export interface ServerStatus {
    service:    string;
    version:    string;
    hermod:     string | null;
    startedAt:  string;
    timestamp:  string;
}

/** A request the server answered with something other than 2xx. */
export class ApiError extends Error {

    constructor(public readonly status:  number,
                message:                 string) {
        super(message);
        this.name = 'ApiError';
    }

    get isUnauthorized(): boolean {
        return this.status === 401;
    }

}

async function getJSON<T>(path: string): Promise<T> {

    const response = await fetch(config.apiBase + path, {
        headers:      { 'Accept': 'application/json' },
        credentials:  'same-origin'
    });

    if (!response.ok)
        throw new ApiError(response.status, `${response.status} ${response.statusText}`);

    return await response.json() as T;

}

export const api = {

    status: (): Promise<ServerStatus> => getJSON<ServerStatus>('/status')

};
