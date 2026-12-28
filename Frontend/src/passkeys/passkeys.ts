// Passkeys in this browser: one made for the login signed in, and signing in
// with one - a finger, a face, a PIN or a security key instead of a password.

import { api, type PasskeyInfo, type SessionInfo } from '../api/client.ts';
import { decodeOptions, encodeCredential } from './encoding.ts';

/** Whether this browser can, here: not over plain HTTP from another machine. */
export function canUsePasskeys(): boolean {
    return window.isSecureContext && 'PublicKeyCredential' in window && 'credentials' in navigator;
}

/** Signs in; null where whoever sits there thought better of it. */
export async function signInWithPasskey(): Promise<SessionInfo | null> {

    const { ceremony, options }  = await api.passkeySignInOptions();
    const credential             = await asked(() => navigator.credentials.get({ publicKey: decodeOptions(options) as unknown as PublicKeyCredentialRequestOptions }));

    return credential === null
               ? null
               : await api.signInWithPasskey(ceremony, encodeCredential(credential));

}

/** A new passkey for the login signed in; null where it was called off. */
export async function addPasskey(password: string, name: string): Promise<PasskeyInfo | null> {

    const { ceremony, options }  = await api.passkeyOptions(password);
    const credential             = await asked(() => navigator.credentials.create({ publicKey: decodeOptions(options) as unknown as PublicKeyCredentialCreationOptions }));

    return credential === null
               ? null
               : await api.addPasskey(ceremony, name, encodeCredential(credential));

}

async function asked(ask: () => Promise<Credential | null>): Promise<PublicKeyCredential | null> {

    try
    {
        return await ask() as PublicKeyCredential | null;
    }
    catch (error)
    {

        if (error instanceof DOMException && (error.name === 'NotAllowedError' || error.name === 'AbortError'))
            return null;

        if (error instanceof DOMException && error.name === 'InvalidStateError')
            throw new Error('There is a passkey of yours on this device already.');

        if (error instanceof DOMException && error.name === 'SecurityError')
            throw new Error('The browser does not take passkeys for this address: it needs a host name, and a certificate it trusts.');

        throw error;

    }

}
