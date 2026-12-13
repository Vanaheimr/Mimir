// What the file browser decides without a browser - src/browser/logic.ts.
//
//   npm test

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';

import { breadcrumbs, browserURL, checkName, extensionOf, iconFor, maxTextPreview, pathFromBrowserURL,
         previewKind, sortEntries, stemLength } from '../src/browser/logic.ts';


function file(name, size = 1, modified = '2026-12-01T00:00:00Z') {
    return { name, path: '/x/' + name, type: 'file', modified, canWrite: true, canRemove: true, size, etag: '"e"' };
}

function folder(name, type = 'directory', modified = '2026-12-01T00:00:00Z') {
    return { name, path: '/x/' + name, type, modified, canWrite: true, canRemove: type === 'directory' };
}


describe('browserURL and pathFromBrowserURL', () => {

    it('show the root at /files', () => {
        assert.equal(browserURL('/'), '/files');
        assert.equal(pathFromBrowserURL('/files'),  '/');
        assert.equal(pathFromBrowserURL('/files/'), '/');
    });

    it('are each other\'s inverse, whatever the names', () => {
        for (const path of ['/home', '/home/a b', '/home/a+b', '/home/100%', '/home/#1?', '/Ünï/ñ', '/a/b/c'])
            assert.equal(pathFromBrowserURL(browserURL(path)), path, path);
    });

    it('keep an encoded slash inside one name', () => {
        assert.equal(pathFromBrowserURL('/files/a%2Fb'), '/a/b');
        // The server refuses such a name; the browser only must not split it in two.
        assert.equal(pathFromBrowserURL('/files/a%2Fb').split('/').length, 3);
    });

    it('are null for URLs that are not the browser\'s, or do not decode', () => {
        assert.equal(pathFromBrowserURL('/'),           null);
        assert.equal(pathFromBrowserURL('/filesystem'), null);
        assert.equal(pathFromBrowserURL('/files/%E0'),  null);
    });

});


describe('breadcrumbs', () => {

    it('start at the root, and end at the path', () => {
        assert.deepEqual(breadcrumbs('/'), [{ name: '', path: '/' }]);
        assert.deepEqual(breadcrumbs('/home/2026'), [
            { name: '',     path: '/' },
            { name: 'home', path: '/home' },
            { name: '2026', path: '/home/2026' }
        ]);
    });

});


describe('sortEntries', () => {

    const entries = [file('b.txt', 30, '2026-12-03T00:00:00Z'), folder('zeta'), file('file 10.txt', 10), file('file 2.txt', 20, '2026-12-02T00:00:00Z'), folder('Alpha', 'mount')];

    it('puts folders first, and names in natural order', () => {
        assert.deepEqual(sortEntries(entries, 'name', 'asc').map(e => e.name),
                         ['Alpha', 'zeta', 'b.txt', 'file 2.txt', 'file 10.txt']);
    });

    it('turns the order round, but keeps folders first', () => {
        assert.deepEqual(sortEntries(entries, 'name', 'desc').map(e => e.name),
                         ['zeta', 'Alpha', 'file 10.txt', 'file 2.txt', 'b.txt']);
    });

    it('sorts by size and time, by name where they are equal', () => {
        assert.deepEqual(sortEntries(entries, 'size', 'desc').map(e => e.name),
                         ['zeta', 'Alpha', 'b.txt', 'file 2.txt', 'file 10.txt']);
        assert.deepEqual(sortEntries(entries, 'modified', 'asc').map(e => e.name),
                         ['Alpha', 'zeta', 'file 10.txt', 'file 2.txt', 'b.txt']);
    });

    it('leaves the list it was given as it was', () => {
        const before = entries.map(e => e.name);
        sortEntries(entries, 'size', 'asc');
        assert.deepEqual(entries.map(e => e.name), before);
    });

});


describe('previewKind and iconFor', () => {

    it('preview what the browser shows safely', () => {
        assert.equal(previewKind(file('a.JPG')),     'image');
        assert.equal(previewKind(file('a.mp4')),     'video');
        assert.equal(previewKind(file('a.flac')),    'audio');
        assert.equal(previewKind(file('README.md')), 'text');
    });

    it('do not preview what can run script, nor folders, nor long texts', () => {
        assert.equal(previewKind(file('a.svg')),   null);
        assert.equal(previewKind(file('a.html')),  null);
        assert.equal(previewKind(file('a.pdf')),   null);
        assert.equal(previewKind(folder('a.jpg')), null);
        assert.equal(previewKind(file('big.log', maxTextPreview + 1)), null);
    });

    it('pick an icon by type and extension', () => {
        assert.equal(iconFor(folder('home', 'home')),     'fa-house');
        assert.equal(iconFor(folder('shared', 'mount')),  'fa-hard-drive');
        assert.equal(iconFor(folder('teams', 'virtual')), 'fa-folder-tree');
        assert.equal(iconFor(folder('2026')),             'fa-folder');
        assert.equal(iconFor(file('a.pdf')),              'fa-file-pdf');
        assert.equal(iconFor(file('a.tar.gz')),           'fa-file-zipper');
        assert.equal(iconFor(file('a.png')),              'fa-file-image');
        assert.equal(iconFor(file('big.log', maxTextPreview + 1)), 'fa-file-lines');
        assert.equal(iconFor(file('Makefile')),           'fa-file');
    });

    it('know a leading dot is not an extension', () => {
        assert.equal(extensionOf('.gitignore'), '');
        assert.equal(extensionOf('a.b.TXT'),    'txt');
    });

});


describe('checkName', () => {

    it('takes ordinary names', () => {
        for (const name of ['a.txt', 'Ünïcödé ñ.md', 'a+b c', '100%', '#1', '.gitignore', 'console.log'])
            assert.equal(checkName(name), null, name);
    });

    it('refuses what the server refuses', () => {
        for (const name of ['', '.', '..', 'a/b', 'a\\b', 'a:b', 'a?', 'a*', 'a"b', 'a<b', 'a|b', 'tab\there',
                            'trailing.', 'trailing ', 'CON', 'nul.txt', 'com1', 'LPT¹.log', '.mimir-upload', 'x'.repeat(256)])
            assert.notEqual(checkName(name), null, JSON.stringify(name));
    });

});


describe('stemLength', () => {

    it('selects a name without its extension', () => {
        assert.equal(stemLength('photo.jpg'),  5);
        assert.equal(stemLength('a.tar.gz'),   5);
        assert.equal(stemLength('.gitignore'), 10);
        assert.equal(stemLength('Makefile'),   8);
    });

});


import { afterSignIn, signInURL } from '../src/navigation.ts';

describe('signInURL and afterSignIn', () => {

    it('come back to the page that sent to signing in', () => {
        assert.equal(signInURL('/files/home'), '/signin?next=%2Ffiles%2Fhome');
        assert.equal(afterSignIn(new URLSearchParams(signInURL('/files/a b?x=1').split('?')[1]).get('next')), '/files/a b?x=1');
        assert.equal(signInURL('/'), '/signin');
    });

    it('go to the files rather than off this site', () => {
        for (const next of [null, '', 'https://evil.example/', '//evil.example/', '/\\evil.example', 'javascript:alert(1)', '/signin', '/signin?next=/x'])
            assert.equal(afterSignIn(next), '/files', String(next));
    });

});
