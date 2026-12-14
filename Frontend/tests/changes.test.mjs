// What a change on the server means for the page - src/changes/logic.ts.
//
//   npm test

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';

import { affects, isAtOrBelow, quotaRefusal, quotaShare, touchesHome } from '../src/changes/logic.ts';


function change(type, path, from) {
    return { type, path, ...(from !== undefined ? { from } : {}), time: '2026-12-14T00:00:00Z' };
}


describe('isAtOrBelow', () => {

    it('is the path itself, or one below it - not one that only begins alike', () => {
        assert.equal(isAtOrBelow('/home',        '/home'), true);
        assert.equal(isAtOrBelow('/home/a/b',    '/home'), true);
        assert.equal(isAtOrBelow('/homework',    '/home'), false);
        assert.equal(isAtOrBelow('/anything',    '/'),     true);
    });

});

describe('affects', () => {

    it('is what came, changed or went in the folder', () => {
        assert.equal(affects('/home', change('created', '/home/a.txt')), true);
        assert.equal(affects('/home', change('changed', '/home/a.txt')), true);
        assert.equal(affects('/home', change('removed', '/home/a.txt')), true);
        assert.equal(affects('/',     change('created', '/photos')),     true);
    });

    it('is not what happens deeper down, nor beside it', () => {
        assert.equal(affects('/home', change('created', '/home/trips/a.jpg')), false);
        assert.equal(affects('/home', change('created', '/photos/a.jpg')),     false);
        assert.equal(affects('/home', change('changed', '/home')),             false, 'the folder itself, changed, looks the same inside');
    });

    it('is a move into or out of the folder', () => {
        assert.equal(affects('/home',   change('moved', '/photos/a.jpg', '/home/a.jpg')), true);
        assert.equal(affects('/photos', change('moved', '/photos/a.jpg', '/home/a.jpg')), true);
        assert.equal(affects('/team',   change('moved', '/photos/a.jpg', '/home/a.jpg')), false);
    });

    it('is the folder, or one above it, removed or moved away', () => {
        assert.equal(affects('/home/trips/2026', change('removed', '/home/trips')),                 true);
        assert.equal(affects('/home/trips/2026', change('moved',   '/home/old', '/home/trips')),    true);
        assert.equal(affects('/home/trips',      change('removed', '/home/tripsx')),                false);
    });

    it('is everything after a rescan', () => {
        assert.equal(affects('/team/deep/down', change('rescan', '/')), true);
    });

});

describe('touchesHome', () => {

    it('is a change in /home, a move into or out of it, and a rescan', () => {
        assert.equal(touchesHome(change('created', '/home/a')),               true);
        assert.equal(touchesHome(change('moved',   '/photos/a', '/home/a')),  true);
        assert.equal(touchesHome(change('created', '/photos/a')),             false);
        assert.equal(touchesHome(change('rescan',  '/')),                     true);
    });

});

describe('quotaShare', () => {

    it('is how full the quota is - beyond 1 where it was made smaller', () => {
        assert.equal(quotaShare(5, 10),  0.5);
        assert.equal(quotaShare(15, 10), 1.5);
        assert.equal(quotaShare(0, 0),   1);
        assert.equal(quotaShare(1, 0),   Infinity);
    });

});

describe('quotaRefusal', () => {

    const bytes = n => `${n} B`;

    it('refuses what does not fit into /home', () => {
        assert.equal(quotaRefusal('/home/a', 6, { limit: 10, used: 5 }, bytes), 'It does not fit: 5 B of your 10 B in /home are free, and this has 6 B.');
        assert.equal(quotaRefusal('/home/a', 5, { limit: 10, used: 5 }, bytes), null);
        assert.equal(quotaRefusal('/home/a', 1, { limit: 10, used: 12 }, bytes), 'It does not fit: 0 B of your 10 B in /home are free, and this has 1 B.');
    });

    it('leaves alone what goes elsewhere, and logins without a quota', () => {
        assert.equal(quotaRefusal('/shared/a', 100, { limit: 10, used: 5 },  bytes), null);
        assert.equal(quotaRefusal('/home/a',   100, { limit: null, used: 5 }, bytes), null);
        assert.equal(quotaRefusal('/home/a',   100, undefined,                bytes), null);
    });

});
