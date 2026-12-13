// What the file browser decides without a browser: which URL shows which
// directory, the crumbs above it, the order of the entries, their icons,
// what can be previewed, and which names the server will refuse. Pure
// functions, checked by "npm test".

import type { Entry } from '../api/client.ts';
import { encodePath, segmentsOf } from '../api/paths.ts';


// ---------------------------------------------------------------------------
// Page URLs
// ---------------------------------------------------------------------------

/** The route every directory is shown below. */
export const browserRoot = '/files';

/** The page that shows a directory: "/files", "/files/home/a%20b". */
export function browserURL(path: string): string {
    return browserRoot + encodePath(path);
}

/**
 * The directory a page URL shows - the pathname as the browser has it,
 * still percent-encoded, so that a name with an encoded '/' in it stays one
 * name rather than becoming two. Null for a URL the browser does not own,
 * or one that does not decode.
 */
export function pathFromBrowserURL(pathname: string): string | null {

    if (pathname !== browserRoot && !pathname.startsWith(browserRoot + '/'))
        return null;

    try
    {
        return '/' + pathname.slice(browserRoot.length).
                              split('/').
                              filter(segment => segment.length > 0).
                              map(segment => decodeURIComponent(segment)).
                              join('/');
    }
    catch
    {
        return null;
    }

}


// ---------------------------------------------------------------------------
// Breadcrumbs
// ---------------------------------------------------------------------------

export interface Crumb {
    name:  string;
    path:  string;
}

/** The directories from the root down to the path, the path included. */
export function breadcrumbs(path: string): Crumb[] {

    const segments  = segmentsOf(path);
    const crumbs    = [{ name: '', path: '/' }];

    segments.forEach((segment, index) => {
        crumbs.push({ name: segment, path: '/' + segments.slice(0, index + 1).join('/') });
    });

    return crumbs;

}


// ---------------------------------------------------------------------------
// Order
// ---------------------------------------------------------------------------

export type SortKey        = 'name' | 'size' | 'modified';
export type SortDirection  = 'asc' | 'desc';

const collator = new Intl.Collator(undefined, { numeric: true, sensitivity: 'base' });

/** Whether an entry is something to go into rather than to open. */
export function isFolder(entry: Entry): boolean {
    return entry.type !== 'file';
}

/**
 * The entries in the order asked for: folders always before files, as every
 * file manager has them, and names in natural order - "file 2" before
 * "file 10". Equal sizes or times fall back to the name.
 */
export function sortEntries(entries: readonly Entry[], key: SortKey, direction: SortDirection): Entry[] {

    const sign = direction === 'asc' ? 1 : -1;

    const byKey = (a: Entry, b: Entry): number => {

        switch (key)
        {

            case 'size':
                return (a.size ?? 0) - (b.size ?? 0);

            case 'modified':
                return Date.parse(a.modified) - Date.parse(b.modified);

            default:
                return 0;

        }

    };

    return [...entries].sort((a, b) =>
               Number(isFolder(b)) - Number(isFolder(a)) ||
               sign * byKey(a, b) ||
               sign * collator.compare(a.name, b.name));

}


// ---------------------------------------------------------------------------
// Kinds of files
// ---------------------------------------------------------------------------

export type PreviewKind = 'image' | 'video' | 'audio' | 'text';

/** Extensions, lower case, by what the browser can show of them. */
const previews: Record<PreviewKind, readonly string[]> = {
    // Not SVG: it can carry script, and the server sends it as a download.
    image:  ['png', 'jpg', 'jpeg', 'gif', 'webp', 'avif', 'bmp', 'ico'],
    video:  ['mp4', 'm4v', 'webm', 'ogv', 'mov'],
    audio:  ['mp3', 'm4a', 'aac', 'oga', 'ogg', 'opus', 'wav', 'flac'],
    text:   ['txt', 'md', 'markdown', 'log', 'csv', 'tsv', 'json', 'xml', 'yml', 'yaml', 'toml', 'ini', 'conf', 'cfg',
             'cs', 'ts', 'js', 'mjs', 'py', 'rs', 'go', 'java', 'c', 'h', 'cpp', 'hpp', 'sh', 'ps1', 'sql', 'css', 'scss']
};

/** The largest text shown in the browser; above it, a download. */
export const maxTextPreview = 1024 * 1024;

/** The extension of a name, lower case; "" for none, or a name that only starts with a dot. */
export function extensionOf(name: string): string {
    const dot = name.lastIndexOf('.');
    return dot > 0 ? name.slice(dot + 1).toLowerCase() : '';
}

/** What the browser can show of a file in the page itself, if anything. */
export function previewKind(entry: Entry): PreviewKind | null {

    if (entry.type !== 'file')
        return null;

    const extension = extensionOf(entry.name);

    for (const kind of Object.keys(previews) as PreviewKind[])
        if (previews[kind].includes(extension))
            return kind === 'text' && (entry.size ?? 0) > maxTextPreview
                       ? null
                       : kind;

    return null;

}

const archives   = ['zip', '7z', 'rar', 'tar', 'gz', 'tgz', 'bz2', 'xz', 'zst'];
const documents  = ['doc', 'docx', 'odt', 'rtf'];
const sheets     = ['xls', 'xlsx', 'ods'];
const slides     = ['ppt', 'pptx', 'odp'];
const code       = ['html', 'htm', 'svg', 'cs', 'ts', 'js', 'mjs', 'py', 'rs', 'go', 'java', 'c', 'h', 'cpp', 'hpp', 'sh', 'ps1', 'sql', 'css', 'scss', 'json', 'xml'];

/** The FontAwesome icon of an entry: "fa-folder", "fa-house", "fa-file-image", ... */
export function iconFor(entry: Entry): string {

    switch (entry.type)
    {
        case 'home':       return 'fa-house';
        case 'mount':      return 'fa-hard-drive';
        case 'virtual':    return 'fa-folder-tree';
        case 'directory':  return 'fa-folder';
    }

    const extension = extensionOf(entry.name);

    if (extension === 'pdf')               return 'fa-file-pdf';
    if (archives.includes(extension))      return 'fa-file-zipper';
    if (documents.includes(extension))     return 'fa-file-word';
    if (sheets.includes(extension))        return 'fa-file-excel';
    if (slides.includes(extension))        return 'fa-file-powerpoint';
    if (code.includes(extension))          return 'fa-file-code';

    switch (previewKind({ ...entry, size: 0 }))
    {
        case 'image':  return 'fa-file-image';
        case 'video':  return 'fa-file-video';
        case 'audio':  return 'fa-file-audio';
        case 'text':   return 'fa-file-lines';
    }

    return 'fa-file';

}


// ---------------------------------------------------------------------------
// Names
// ---------------------------------------------------------------------------

const forbidden    = /[/\\:*?"<>|]/;
const control      = /\p{Cc}/u;
const deviceNames  = new Set(['CON', 'PRN', 'AUX', 'NUL',
                              ...[1, 2, 3, 4, 5, 6, 7, 8, 9, '¹', '²', '³'].flatMap(n => [`COM${n}`, `LPT${n}`])]);

/**
 * Why the server would refuse a name for a file or folder, or null when it
 * would take it - the rules of VirtualPath.IsValidName, asked before the
 * request rather than after it.
 */
export function checkName(name: string): string | null {

    if (name.length === 0)
        return 'A name cannot be empty.';

    if (name === '.' || name === '..')
        return `'${name}' is not a name.`;

    if (name.length > 255)
        return `A name can have at most 255 characters, and this one has ${name.length}.`;

    if (forbidden.test(name))
        return 'A name cannot have any of / \\ : * ? " < > | in it.';

    if (control.test(name))
        return 'A name cannot have a control character in it.';

    if (name.endsWith('.') || name.endsWith(' '))
        return 'A name cannot end in a dot or a space.';

    if (deviceNames.has(name.split('.')[0]!.trimEnd().toUpperCase()))
        return `'${name}' is a device name on Windows.`;

    if (name.toLowerCase().startsWith('.mimir-'))
        return "Names beginning with '.mimir-' are Mimir's own.";

    return null;

}

/** The part of a name a rename selects first: without its extension. */
export function stemLength(name: string): number {
    const dot = name.lastIndexOf('.');
    return dot > 0 ? dot : name.length;
}
