// How numbers and times are shown. Pure functions without the DOM, so that
// they can be checked by "npm test" without a browser.

const units = ['B', 'KiB', 'MiB', 'GiB', 'TiB', 'PiB'];

/**
 * A length in bytes as a person reads it: "0 B", "999 B", "1.0 KiB",
 * "12.3 MiB". Binary units, because that is what file managers on every
 * platform but macOS show, and one decimal from KiB up.
 */
export function formatBytes(bytes: number): string {

    if (!Number.isFinite(bytes) || bytes < 0)
        return '?';

    let value  = bytes;
    let unit   = 0;

    while (value >= 1024 && unit < units.length - 1) {
        value /= 1024;
        unit++;
    }

    return unit === 0
               ? `${value} B`
               : `${value.toFixed(1)} ${units[unit]}`;

}

/**
 * How long ago something was, coarsely: "just now", "5 minutes ago",
 * "3 hours ago", "2 days ago" - and the date itself from a month on.
 */
export function formatAge(then: Date, now: Date = new Date()): string {

    const seconds = Math.round((now.getTime() - then.getTime()) / 1000);

    if (seconds < 45)
        return 'just now';

    const minutes = Math.round(seconds / 60);
    if (minutes < 60)
        return minutes === 1 ? '1 minute ago' : `${minutes} minutes ago`;

    const hours = Math.round(minutes / 60);
    if (hours < 24)
        return hours === 1 ? '1 hour ago' : `${hours} hours ago`;

    const days = Math.round(hours / 24);
    if (days < 30)
        return days === 1 ? 'yesterday' : `${days} days ago`;

    return then.toISOString().slice(0, 10);

}
