// What the administration and the passkeys decide without a browser -
// src/admin/logic.ts, src/passkeys/encoding.ts.
//
//   npm test

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';

import { describeGrants, parseGroups, parseSize, peerState, sizeText } from '../src/admin/logic.ts';
import { decodeOptions, encodeCredential, fromBase64Url, suggestName, toBase64Url } from '../src/passkeys/encoding.ts';


describe('sizes', () => {

    it('are read as people type them', () => {
        assert.equal(parseSize('500M'),      500 * 1024 ** 2);
        assert.equal(parseSize(' 1.5 GiB '), 1.5 * 1024 ** 3);
        assert.equal(parseSize('1,5g'),      1.5 * 1024 ** 3);
        assert.equal(parseSize('2000'),      2000);
        assert.equal(parseSize('0'),         0);
        assert.equal(parseSize(''),          null, 'no quota');
        for (const wrong of ['x', '-1', '10X', '1 2', 'G'])
            assert.equal(parseSize(wrong), undefined, wrong);
    });

    it('come back as they were', () => {
        for (const bytes of [0, 1, 1000, 1024, 1536, 10 * 1024 ** 3, 5 * 1024 ** 4])
            assert.equal(parseSize(sizeText(bytes)), bytes);
        assert.equal(sizeText(10 * 1024 ** 3), '10G');
        assert.equal(sizeText(null),           '');
    });

});

describe('groups and grants', () => {

    it('are read with and without the @, each once', () => {
        assert.deepEqual(parseGroups(' @family, friends  family;x'), ['family', 'friends', 'x']);
        assert.deepEqual(parseGroups(''), []);
    });

    it('are said in a few words', () => {
        assert.equal(describeGrants([]), 'nobody yet');
        assert.equal(describeGrants([{ principal: '@family', access: 'rw' }, { principal: '*', access: 'r' }]), 'changes: @family; reads: everybody');
    });

});

describe('another server', () => {

    const now = new Date('2026-12-28T12:00:00Z');

    it('is good, behind, away or new', () => {
        assert.equal(peerState({ behind: 0, lastContact: null, lastError: null }, now),                    'new');
        assert.equal(peerState({ behind: 0, lastContact: '2026-12-28T11:59:00Z', lastError: null }, now),  'good');
        assert.equal(peerState({ behind: 3, lastContact: '2026-12-28T11:59:00Z', lastError: null }, now),  'behind');
        assert.equal(peerState({ behind: 0, lastContact: '2026-12-28T11:00:00Z', lastError: null }, now),  'away');
        assert.equal(peerState({ behind: 0, lastContact: '2026-12-28T11:59:00Z', lastError: 'x' }, now),   'away');
    });

});

describe('passkeys', () => {

    const bytes = (...values) => Uint8Array.from(values).buffer;

    it('carry bytes as base64url', () => {
        assert.equal(toBase64Url(bytes(251, 255, 254)), '-__-');
        assert.equal(toBase64Url(bytes(1)),             'AQ');
        for (const value of [bytes(), bytes(0), bytes(1, 2), bytes(255, 254, 253, 252)])
            assert.deepEqual(fromBase64Url(toBase64Url(value)), value);
    });

    it('give the browser bytes, and leave the rest as it is', () => {
        const decoded = decodeOptions({ challenge: 'AQI', rpId: 'example.org', user: { id: 'Aw', name: 'alice' }, excludeCredentials: [{ type: 'public-key', id: 'BA' }] });
        assert.deepEqual(decoded, { challenge: bytes(1, 2), rpId: 'example.org', user: { id: bytes(3), name: 'alice' }, excludeCredentials: [{ type: 'public-key', id: bytes(4) }] });
    });

    it('give the server what the authenticator said', () => {
        assert.deepEqual(encodeCredential({ id: 'AQ', rawId: bytes(1), type: 'public-key',
                                            response: { clientDataJSON: bytes(2), authenticatorData: bytes(3), signature: bytes(4), userHandle: null } }),
                         { id: 'AQ', rawId: 'AQ', type: 'public-key', response: { clientDataJSON: 'Ag', authenticatorData: 'Aw', signature: 'BA' } });
    });

    it('are called after browser and system', () => {
        assert.equal(suggestName('Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0 Safari/537.36 Edg/140.0'), 'Edge on Windows');
        assert.equal(suggestName('Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 Version/18.0 Safari/604.1'), 'Safari on iOS');
        assert.equal(suggestName('Mozilla/5.0 (X11; Linux x86_64; rv:140.0) Gecko/20100101 Firefox/140.0'), 'Firefox on Linux');
    });

});
