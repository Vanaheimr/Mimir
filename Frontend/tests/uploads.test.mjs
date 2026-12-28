// What uploads decide without a browser - src/uploads/logic.ts.
//
//   npm test

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';

import { flatName, folderOf, foldersNeeded, isPassing, parseUnfinished, pieceEnd, pieceSize, placeIn, retryDelay, unfinishedOf } from '../src/uploads/logic.ts';


describe('an upload in pieces', () => {

    it('ends its last piece where the file ends', () => {
        assert.equal(pieceEnd(0, 10),                         10);
        assert.equal(pieceEnd(0, pieceSize),                  pieceSize);
        assert.equal(pieceEnd(0, pieceSize + 1),              pieceSize);
        assert.equal(pieceEnd(pieceSize, pieceSize + 1),      pieceSize + 1);
        assert.equal(pieceEnd(0, 0),                          0);
    });

    it('waits longer from attempt to attempt, and never longer than half a minute', () => {
        assert.deepEqual([1, 2, 3, 6, 50].map(retryDelay), [1000, 2000, 4000, 30_000, 30_000]);
    });

    it('is tried again after what passes, and after nothing else', () => {
        assert.deepEqual([0, 429, 502, 503, 504].map(isPassing), [true, true, true, true, true]);
        assert.deepEqual([400, 401, 403, 404, 412, 500, 507].map(isPassing), Array(7).fill(false));
    });

});

describe('an unfinished upload', () => {

    const one = { id: 'u1', login: 'alice', directory: '/home', name: 'a.iso', size: 5, lastModified: 7, began: 1000 };

    it('goes on with the same file, in the same place, of the same login', () => {
        const file = { name: 'a.iso', size: 5, lastModified: 7 };
        assert.equal(unfinishedOf([one], 'alice', '/home', file)?.id,                       'u1');
        assert.equal(unfinishedOf([one], 'bob',   '/home', file),                           null);
        assert.equal(unfinishedOf([one], 'alice', '/team', file),                           null);
        assert.equal(unfinishedOf([one], 'alice', '/home', { ...file, size: 6 }),           null);
        assert.equal(unfinishedOf([one], 'alice', '/home', { ...file, lastModified: 8 }),   null, 'it was changed since');
    });

    it('is read back, and whatever else is there is not', () => {
        assert.deepEqual(parseUnfinished(JSON.stringify([one, { id: 1 }, null, 'x']), 2000), [one]);
        assert.deepEqual(parseUnfinished(JSON.stringify([one]), 1000 + 8 * 24 * 60 * 60 * 1000), [], 'the server forgot it long ago');
        assert.deepEqual(parseUnfinished('{',  0), []);
        assert.deepEqual(parseUnfinished(null, 0), []);
        assert.deepEqual(parseUnfinished('{}', 0), []);
    });

});

describe('folders', () => {

    it('are made from the outside in, each once', () => {
        assert.deepEqual(foldersNeeded(['/a/b/c', '/a', '', '/d/e']), ['/a', '/d', '/a/b', '/d/e', '/a/b/c']);
        assert.deepEqual(foldersNeeded([]), []);
    });

    it('are where the picked file says', () => {
        assert.equal(folderOf('photos/2026/a.jpg'),  '/photos/2026');
        assert.equal(folderOf('a.jpg'),              '');
        assert.equal(folderOf(''),                   '');
    });

    it('go below the directory they are dropped into', () => {
        assert.equal(placeIn('/home', '/photos/2026'),  '/home/photos/2026');
        assert.equal(placeIn('/',     '/photos'),       '/photos');
        assert.equal(placeIn('/home', ''),              '/home');
    });

    it('become part of the name in a letter box', () => {
        assert.equal(flatName('/photos/2026', 'a.jpg'),  'photos - 2026 - a.jpg');
        assert.equal(flatName('', 'a.jpg'),              'a.jpg');
        assert.equal(flatName('/' + 'x'.repeat(250), 'a.jpg'), 'a.jpg', 'too long together');
    });

});
