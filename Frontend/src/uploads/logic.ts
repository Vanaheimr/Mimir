// What an upload decides without a browser: how long to wait after a break,
// where the next piece ends, what an interrupted upload is remembered by,
// and where the files of a folder go. Pure functions, checked by "npm test".

import { joinPath, nameOf, parentOf, segmentsOf } from '../api/paths.ts';

/** Files up to this size go in one request, and from the start again after a break. */
export const smallFile = 8 * 1024 * 1024;

/** How much of a larger file one request carries: what a proxy that breaks requests off costs at most. */
export const pieceSize = 32 * 1024 * 1024;

/** How often a request is tried again without anything of the file having arrived in between. */
export const maxAttempts = 12;

/** How long to wait before the attempt, in milliseconds: a second first, half a minute at most. */
export function retryDelay(attempt: number): number {
    return Math.min(30_000, 1000 * 2 ** Math.max(0, attempt - 1));
}

/** Where the piece that begins at the offset ends. */
export function pieceEnd(offset: number, size: number): number {
    return Math.min(size, offset + pieceSize);
}

/** Whether a request that failed this way may work when it is sent again. */
export function isPassing(status: number): boolean {
    return status === 0 || status === 408 || status === 429 || status === 502 || status === 503 || status === 504;
}

/** A file as it was picked: what tells it from another version of it. */
export interface PickedFile {
    name:          string;
    size:          number;
    lastModified:  number;
}

/** An upload this browser began and did not finish. */
export interface Unfinished extends PickedFile {
    /** The server's name for it. */
    id:         string;
    login:      string;
    directory:  string;
    /** When it began, in milliseconds; the server forgets it after a day without a piece. */
    began:      number;
}

/**
 * The unfinished upload that a file picked now goes on with: of the same
 * login, to the same place, and - as far as a browser can tell without
 * reading it all - the same file.
 */
export function unfinishedOf(all: readonly Unfinished[], login: string, directory: string, file: PickedFile): Unfinished | null {
    return all.find(one => one.login        === login         &&
                           one.directory    === directory     &&
                           one.name         === file.name     &&
                           one.size         === file.size     &&
                           one.lastModified === file.lastModified) ?? null;
}

/** What was kept, as far as it is what this version writes. */
export function parseUnfinished(text: string | null, now: number): Unfinished[] {

    try
    {

        const parsed: unknown = JSON.parse(text ?? '[]');

        return Array.isArray(parsed)
                   ? (parsed as Partial<Unfinished>[]).filter((one): one is Unfinished =>
                         one !== null && typeof one === 'object' &&
                         typeof one.id        === 'string' && typeof one.login        === 'string' &&
                         typeof one.directory === 'string' && typeof one.name         === 'string' &&
                         typeof one.size      === 'number' && typeof one.lastModified === 'number' &&
                         typeof one.began     === 'number' && now - one.began < 7 * 24 * 60 * 60 * 1000)
                   : [];

    }
    catch
    {
        return [];
    }

}


/** A file, and where it is below what was picked or dropped: "" beside it, "/photos/2026" in a folder. */
export interface FoundFile<T> {
    file:    T;
    folder:  string;
}

/** The folder of a file picked with its folder: "photos/2026/a.jpg" is in "/photos/2026". */
export function folderOf(webkitRelativePath: string): string {
    const parent = parentOf(webkitRelativePath);
    return parent === '/' ? '' : parent;
}

/**
 * Every folder that has to be there for these, the outer ones first - each
 * once, whether or not there is a file directly in it.
 */
export function foldersNeeded(folders: Iterable<string>): string[] {

    const needed = new Set<string>();

    for (const folder of folders) {
        const segments = segmentsOf(folder);
        for (let depth = 1; depth <= segments.length; depth++)
            needed.add('/' + segments.slice(0, depth).join('/'));
    }

    return [...needed].sort((a, b) => segmentsOf(a).length - segmentsOf(b).length || (a < b ? -1 : a > b ? 1 : 0));

}

/** Where a folder found below what was dropped goes, in the directory it was dropped into. */
export function placeIn(directory: string, folder: string): string {
    return segmentsOf(folder).reduce(joinPath, directory);
}

/**
 * The one name a file of a folder gets in a letter box, which has no
 * folders: "photos - 2026 - a.jpg". The end of a name too long is what
 * matters, and stays.
 */
export function flatName(folder: string, name: string): string {
    const whole = [...segmentsOf(folder), name].join(' - ');
    return whole.length <= 255 ? whole : nameOf(name).slice(-255);
}
