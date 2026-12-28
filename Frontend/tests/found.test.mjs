// What was dropped onto the page - src/uploads/found.ts - with entries as a
// browser gives them.
//
//   npm test

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';

import { whatWasDropped } from '../src/uploads/found.ts';


const file    = name => ({ isFile: true, name, file: resolve => resolve({ name }) });
const broken  = name => ({ isFile: true, name, file: (_, reject) => reject(new Error('gone')) });

/** A folder that gives its content a hundred at a time, as browsers do. */
const folder  = (name, ...inner) => ({
    isFile: false, name,
    createReader: () => { let at = 0; return { readEntries: resolve => { resolve(inner.slice(at, at + 100)); at += 100; } }; }
});

const dropped = (...entries) => ({ items: entries.map(entry => ({ kind: 'file', webkitGetAsEntry: () => entry })), files: [] });


describe('what was dropped', () => {

    it('is every file in every folder, and the empty folders too', async () => {

        const found = await whatWasDropped(dropped(file('a.txt'), folder('trip', file('b.txt'), folder('day 1', file('c.txt')), folder('empty'))));

        assert.deepEqual(found.files.map(one => `${one.folder}/${one.file.name}`), ['/a.txt', '/trip/b.txt', '/trip/day 1/c.txt']);
        assert.deepEqual(found.folders,    ['/trip', '/trip/day 1', '/trip/empty']);
        assert.deepEqual(found.unreadable, []);

    });

    it('is all of a folder with more than the browser gives at once', async () => {
        const found = await whatWasDropped(dropped(folder('many', ...Array.from({ length: 250 }, (_, i) => file(`${i}`)))));
        assert.equal(found.files.length, 250);
    });

    it('says what could not be read, and goes on', async () => {
        const found = await whatWasDropped(dropped(folder('trip', broken('b.txt'), file('c.txt'))));
        assert.deepEqual(found.unreadable, ['/trip/b.txt']);
        assert.equal(found.files.length,   1);
    });

    it('is the files alone in a browser that knows no entries', async () => {
        const found = await whatWasDropped({ items: [{ kind: 'file' }], files: [{ name: 'a.txt' }] });
        assert.deepEqual(found.files, [{ file: { name: 'a.txt' }, folder: '' }]);
    });

});
