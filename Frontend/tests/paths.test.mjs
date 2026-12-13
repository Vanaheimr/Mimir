// How paths travel in the API's URLs - src/api/paths.ts, checked without a browser.
//
//   npm test

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';

import { encodePath, joinPath, nameOf, parentOf, segmentsOf, webdavAddress } from '../src/api/paths.ts';


describe('encodePath', () => {

    it('is empty for the root', () => {
        assert.equal(encodePath('/'), '');
        assert.equal(encodePath(''),  '');
    });

    it('encodes every segment on its own', () => {
        assert.equal(encodePath('/home/a b.txt'),    '/home/a%20b.txt');
        assert.equal(encodePath('/home/a+b.txt'),    '/home/a%2Bb.txt');
        assert.equal(encodePath('/home/100%.txt'),   '/home/100%25.txt');
        assert.equal(encodePath('/home/#1?.txt'),    '/home/%231%3F.txt');
        assert.equal(encodePath('/home/Ünï.txt'),    '/home/%C3%9Cn%C3%AF.txt');
    });

    it('drops empty segments', () => {
        assert.equal(encodePath('//shared///photos/'), '/shared/photos');
    });

});


describe('joinPath, parentOf, nameOf', () => {

    it('join a name to a directory', () => {
        assert.equal(joinPath('/',            'home'),   '/home');
        assert.equal(joinPath('/home',        'a.txt'),  '/home/a.txt');
        assert.equal(joinPath('/home/',       'a.txt'),  '/home/a.txt');
    });

    it('take a path apart', () => {
        assert.equal(parentOf('/home/a.txt'),  '/home');
        assert.equal(parentOf('/home'),        '/');
        assert.equal(parentOf('/'),            '/');
        assert.equal(nameOf('/home/a.txt'),    'a.txt');
        assert.equal(nameOf('/'),              '');
        assert.deepEqual(segmentsOf('/a/b'),   ['a', 'b']);
    });

});

describe('webdavAddress', () => {

    it('is below /dav, with a slash at its end', () => {
        assert.equal(webdavAddress('https://files.example.org', '/'),                 'https://files.example.org/dav/');
        assert.equal(webdavAddress('https://files.example.org', '/shared/a b#c'),    'https://files.example.org/dav/shared/a%20b%23c/');
    });

});
