// What the pages of links decide without a browser - src/shares/logic.ts.
//
//   npm test

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';

import { expiryOf, formatExpiry, isPublic, linkAddress, pathFromSharedURL, sharedURL } from '../src/shares/logic.ts';


describe('sharedURL and pathFromSharedURL', () => {

    it('round-trip a link and a folder below it', () => {
        assert.equal(sharedURL('abc_-9'),                    '/s/abc_-9');
        assert.equal(sharedURL('abc', '/a b/c#d'),           '/s/abc/a%20b/c%23d');
        assert.deepEqual(pathFromSharedURL('/s/abc'),        { token: 'abc', path: '/' });
        assert.deepEqual(pathFromSharedURL('/s/abc/'),       { token: 'abc', path: '/' });
        assert.deepEqual(pathFromSharedURL('/s/abc/a%20b/c%23d'), { token: 'abc', path: '/a b/c#d' });
    });

    it('know no other URL', () => {
        assert.equal(pathFromSharedURL('/s'),       null);
        assert.equal(pathFromSharedURL('/s/'),      null);
        assert.equal(pathFromSharedURL('/shares'),  null);
        assert.equal(pathFromSharedURL('/files/s'), null);
        assert.equal(pathFromSharedURL('/s/a/%E0'), null, 'no UTF-8');
    });

});

describe('isPublic', () => {

    it('lets a visitor without a login see the sign-in page and links only', () => {
        assert.equal(isPublic('/signin'),       true);
        assert.equal(isPublic('/s/abc'),        true);
        assert.equal(isPublic('/s/abc/x'),      true);
        assert.equal(isPublic('/files'),        false);
        assert.equal(isPublic('/shares'),       false);
        assert.equal(isPublic('/'),             false);
    });

});

describe('linkAddress', () => {

    it('puts the origin in front of the link', () => {
        assert.equal(linkAddress('https://files.example.org',  '/s/abc'), 'https://files.example.org/s/abc');
        assert.equal(linkAddress('https://files.example.org/', '/s/abc'), 'https://files.example.org/s/abc');
    });

});

describe('expiryOf and formatExpiry', () => {

    const now = new Date('2026-12-13T12:00:00Z');

    it('ends a link after the days chosen, or never', () => {
        assert.equal(expiryOf('7', now), '2026-12-20T12:00:00.000Z');
        assert.equal(expiryOf('1', now), '2026-12-14T12:00:00.000Z');
        assert.equal(expiryOf('',  now), null);
    });

    it('says when a link ends', () => {
        assert.equal(formatExpiry(null, now),                        'never');
        assert.equal(formatExpiry('2026-12-13T11:00:00Z', now),      'expired');
        assert.equal(formatExpiry('2026-12-13T12:30:00Z', now),      'within the hour');
        assert.equal(formatExpiry('2026-12-13T18:00:00Z', now),      'in 6 hours');
        assert.equal(formatExpiry('2026-12-14T12:00:00Z', now),      'tomorrow');
        assert.equal(formatExpiry('2026-12-20T12:00:00Z', now),      'in 7 days');
        assert.equal(formatExpiry('2027-03-01T00:00:00Z', now),      '2027-03-01');
    });

});
