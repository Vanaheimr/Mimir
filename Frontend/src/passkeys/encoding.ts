// What a server and an authenticator say to each other, between JSON - with
// bytes as base64url - and what the browser wants: bytes. Pure functions,
// checked by "npm test".

export function toBase64Url(bytes: ArrayBuffer): string {
    return btoa(String.fromCharCode(...new Uint8Array(bytes))).
               replace(/\+/g, '-').
               replace(/\//g, '_').
               replace(/=+$/, '');
}

export function fromBase64Url(text: string): ArrayBuffer {
    const binary = atob(text.replace(/-/g, '+').replace(/_/g, '/'));
    return Uint8Array.from(binary, character => character.charCodeAt(0)).buffer;
}

type JSONObject = Record<string, unknown>;

function withBytes(descriptors: unknown): unknown {
    return (descriptors as JSONObject[] | undefined)?.map(one => ({ ...one, id: fromBase64Url(one['id'] as string) }));
}

/** The options of the server as navigator.credentials.create() and get() take them. */
export function decodeOptions(options: JSONObject): JSONObject {

    const decoded: JSONObject = { ...options, challenge: fromBase64Url(options['challenge'] as string) };
    const user = options['user'] as JSONObject | undefined;

    if (user)
        decoded['user'] = { ...user, id: fromBase64Url(user['id'] as string) };

    for (const list of [ 'excludeCredentials', 'allowCredentials' ])
        if (options[list] !== undefined)
            decoded[list] = withBytes(options[list]);

    return decoded;

}

/** What the authenticator gave, as the server reads it. */
export function encodeCredential(credential: PublicKeyCredential): JSONObject {

    const response: JSONObject = {};
    const given = credential.response as AuthenticatorAttestationResponse & AuthenticatorAssertionResponse;

    for (const name of [ 'clientDataJSON', 'attestationObject', 'authenticatorData', 'signature', 'userHandle' ] as const)
        if (given[name] instanceof ArrayBuffer)
            response[name] = toBase64Url(given[name]);

    if (typeof given.getTransports === 'function')
        response['transports'] = given.getTransports();

    return { id: credential.id, rawId: toBase64Url(credential.rawId), type: credential.type, response };

}

/** What to call a passkey, going by the browser: "Chrome on Windows". */
export function suggestName(userAgent: string): string {

    const browser  = /Edg\//.test(userAgent)      ? 'Edge'    :
                     /OPR\//.test(userAgent)      ? 'Opera'   :
                     /Firefox\//.test(userAgent)  ? 'Firefox' :
                     /Chrome\//.test(userAgent)   ? 'Chrome'  :
                     /Safari\//.test(userAgent)   ? 'Safari'  : 'Browser';

    const system   = /iPhone|iPad/.test(userAgent) ? 'iOS'     :
                     /Android/.test(userAgent)     ? 'Android' :
                     /Windows/.test(userAgent)     ? 'Windows' :
                     /Mac OS X/.test(userAgent)    ? 'macOS'   :
                     /Linux/.test(userAgent)       ? 'Linux'   : '';

    return system === '' ? browser : `${browser} on ${system}`;

}
