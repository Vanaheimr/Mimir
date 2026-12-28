// What was dropped onto the page: files, and folders with everything in
// them. A browser gives the content of a folder a hundred entries at a time.

import type { FoundFile } from './logic.ts';

export interface Found {
    files:       FoundFile<File>[];
    /** Every folder, also the empty ones. */
    folders:     string[];
    /** What could not be read, by its path. */
    unreadable:  string[];
}

/** Everything dropped. To be called within the event: afterwards the browser has forgotten it. */
export async function whatWasDropped(transfer: DataTransfer): Promise<Found> {

    const found: Found = { files: [], folders: [], unreadable: [] };

    // Taken all at once, before the first await.
    const entries  = [...transfer.items].filter(item => item.kind === 'file').map(item => item.webkitGetAsEntry?.() ?? null);

    // A browser that knows no entries has the files alone.
    if (entries.every(entry => entry === null)) {
        found.files.push(...[...transfer.files].map(file => ({ file, folder: '' })));
        return found;
    }

    for (const entry of entries)
        if (entry !== null)
            await walk(entry, '', found);

    return found;

}

async function walk(entry: FileSystemEntry, folder: string, found: Found): Promise<void> {

    try
    {

        if (entry.isFile) {
            const file = await new Promise<File>((resolve, reject) => (entry as FileSystemFileEntry).file(resolve, reject));
            found.files.push({ file, folder });
            return;
        }

        const here    = `${folder}/${entry.name}`;
        const reader  = (entry as FileSystemDirectoryEntry).createReader();

        found.folders.push(here);

        for (;;) {

            const some = await new Promise<FileSystemEntry[]>((resolve, reject) => reader.readEntries(resolve, reject));

            if (some.length === 0)
                return;

            for (const inner of some)
                await walk(inner, here, found);

        }

    }
    catch
    {
        found.unreadable.push(`${folder}/${entry.name}`);
    }

}
