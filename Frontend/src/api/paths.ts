// Paths of the virtual file system, as the API's URLs carry them.
//
// A path is "/" or "/a/b": no empty segments, no trailing slash. In a URL
// every segment is percent-encoded on its own, so that a name with '+', '%',
// '#', '?' or a space reaches the server as it is - the server decodes each
// segment by itself, and refuses an encoded '/' inside a name.

/** The segments of a path: none for the root. */
export function segmentsOf(path: string): string[] {
    return path.split('/').filter(segment => segment.length > 0);
}

/** A path as it goes after a route in a URL: "" for the root, "/a%20b/c" otherwise. */
export function encodePath(path: string): string {
    return segmentsOf(path).map(segment => '/' + encodeURIComponent(segment)).join('');
}

/** The path of a name in a directory. */
export function joinPath(directory: string, name: string): string {
    return '/' + [...segmentsOf(directory), name].join('/');
}

/** The directory a path is in; the root for the root. */
export function parentOf(path: string): string {
    const segments = segmentsOf(path);
    return '/' + segments.slice(0, -1).join('/');
}

/** The last segment of a path; "" for the root. */
export function nameOf(path: string): string {
    return segmentsOf(path).at(-1) ?? '';
}

/**
 * Where a folder is over WebDAV, as a network drive is given it: below
 * "/dav" of this server, with a '/' at its end.
 */
export function webdavAddress(origin: string, path: string): string {
    return `${origin}/dav${encodePath(path)}/`;
}
