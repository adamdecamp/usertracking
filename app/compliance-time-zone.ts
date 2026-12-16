/**
 * Calendar-day arithmetic for compliance due dates.
 *
 * Evidence dates come from filenames (for example 22NOV2025) and are calendar
 * days, not instants. Each information system records the IANA time zone its
 * operators work in, so an item turns Overdue on the same local calendar day
 * for every operator instead of at midnight UTC.
 */

const millisecondsPerDay = 86_400_000;
const maxTimeZoneLength = 64;

/** Commonly used zones listed first in the picker; every other IANA zone follows. */
export const preferredTimeZones = [
  'America/New_York',
  'America/Chicago',
  'America/Denver',
  'America/Phoenix',
  'America/Los_Angeles',
  'America/Anchorage',
  'Pacific/Honolulu',
  'America/Puerto_Rico',
  'Pacific/Guam',
  'Europe/Berlin',
  'Asia/Tokyo',
  'Asia/Seoul',
  'UTC'
] as const;

// Building an Intl.DateTimeFormat is slow (about 0.05 ms), and every compliance status needs one. The dashboard
// computes thousands of statuses per change, so each zone's formatter and validity are built once and reused.
const dateFormatters = new Map<string, Intl.DateTimeFormat | null>();
const maxCachedZones = 200;
function dateFormatterFor(timeZone: string): Intl.DateTimeFormat | null {
  const cached = dateFormatters.get(timeZone);
  if (cached !== undefined) return cached;
  let formatter: Intl.DateTimeFormat | null = null;
  try {
    formatter = new Intl.DateTimeFormat('en-US', {timeZone, year: 'numeric', month: '2-digit', day: '2-digit'});
  } catch {
    formatter = null;
  }
  if (dateFormatters.size >= maxCachedZones) dateFormatters.clear();
  dateFormatters.set(timeZone, formatter);
  return formatter;
}

export function isValidTimeZone(value: unknown): value is string {
  if (typeof value !== 'string' || !value || value.length > maxTimeZoneLength || /[\r\n\u0000]/.test(value))
    return false;
  return dateFormatterFor(value) !== null;
}

/** The time zone of this computer, used until a system has its own zone. */
export function fallbackTimeZone(): string {
  try {
    const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
    return isValidTimeZone(zone) ? zone : 'UTC';
  } catch {
    return 'UTC';
  }
}

/** The calendar date (YYYY-MM-DD) that `at` falls on in `timeZone`. */
let lastCalendarDate: {time: number; zone: string; date: string} | undefined;
export function calendarDateIn(at: Date, timeZone: string): string {
  const zone = isValidTimeZone(timeZone) ? timeZone : 'UTC',
    time = at.getTime();
  // One pass over the users asks about the same moment and zone every time.
  if (lastCalendarDate && lastCalendarDate.time === time && lastCalendarDate.zone === zone)
    return lastCalendarDate.date;
  const parts = dateFormatterFor(zone)!.formatToParts(at);
  const part = (type: Intl.DateTimeFormatPartTypes) => parts.find(item => item.type === type)?.value ?? '';
  const date = `${part('year')}-${part('month')}-${part('day')}`;
  lastCalendarDate = {time, zone, date};
  return date;
}

/** Whole days since 1970-01-01 for a YYYY-MM-DD calendar date, or undefined when invalid. */
export function dayNumberOfCalendarDate(value: string): number | undefined {
  // The three groups always take part in a match, so they are set exactly when the value matched.
  const [, yearText, monthText, dayText] = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value) ?? [];
  if (yearText === undefined || monthText === undefined || dayText === undefined) return;
  const year = Number(yearText),
    month = Number(monthText),
    day = Number(dayText),
    time = Date.UTC(year, month - 1, day),
    check = new Date(time);
  if (check.getUTCFullYear() !== year || check.getUTCMonth() !== month - 1 || check.getUTCDate() !== day) return;
  return Math.round(time / millisecondsPerDay);
}

/**
 * Shows a stored YYYY-MM-DD calendar date, such as an exception's end date, in
 * the operator's date format. Formatting it as UTC keeps the same day: as a
 * local time, UTC midnight falls on the day before anywhere west of UTC.
 */
export function calendarDateLabel(value: string): string {
  const day = dayNumberOfCalendarDate(value);
  if (day === undefined) return value;
  return new Date(day * millisecondsPerDay).toLocaleDateString(undefined, {timeZone: 'UTC'});
}

const shortMonthNames = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];

/**
 * A YYYY-MM-DD calendar date as a fixed English label, such as 'Dec 1, 2026', for the Compliance Trend.
 * Like calendarDateLabel, a value that is not a valid date is returned unchanged.
 */
export function calendarDateLongLabel(value: string): string {
  const day = dayNumberOfCalendarDate(value);
  if (day === undefined) return value;
  const date = new Date(day * millisecondsPerDay);
  return `${shortMonthNames[date.getUTCMonth()] ?? ''} ${date.getUTCDate()}, ${date.getUTCFullYear()}`;
}

/**
 * A moment that falls on the calendar day `date` (YYYY-MM-DD) in `timeZone`, so
 * day-based statuses are computed for that day there. A fixed UTC time would
 * already be the next day east of UTC, or the day before west of it.
 */
export function instantOnCalendarDay(date: string, timeZone: string): Date {
  const target = dayNumberOfCalendarDate(date);
  if (target === undefined) throw new Error('Choose a valid reporting date.');
  let time = target * millisecondsPerDay + 12 * 3_600_000;
  for (let attempt = 0; attempt < 3; attempt++) {
    const shift = target - localDayNumber(new Date(time), timeZone);
    if (!shift) break;
    time += shift * millisecondsPerDay;
  }
  return new Date(time);
}

/** Day number for a date stored as UTC midnight, such as a parsed evidence date. */
export function dayNumberOfUtcDate(value: Date): number {
  return Math.floor(value.getTime() / millisecondsPerDay);
}

/** Day number of the local calendar day that `asOf` falls on in `timeZone`. */
export function localDayNumber(asOf: Date, timeZone: string): number {
  return dayNumberOfCalendarDate(calendarDateIn(asOf, timeZone))!;
}

const systemTimeZones = new Map<string, string>();

/** Refresh the system-to-zone lookup used by compliance status helpers. */
export function registerSystemTimeZones(systems: readonly {id: string; timeZone?: string | undefined}[]): void {
  systemTimeZones.clear();
  for (const system of systems) if (isValidTimeZone(system.timeZone)) systemTimeZones.set(system.id, system.timeZone);
}

/** The zone that decides due dates for users in `systemId`. */
export function complianceTimeZoneFor(systemId?: string): string {
  return (systemId && systemTimeZones.get(systemId)) || fallbackTimeZone();
}

/** Every zone this browser knows, with the preferred zones first. */
export function timeZoneOptions(): string[] {
  let all: string[] = [];
  try {
    all = (Intl as typeof Intl & {supportedValuesOf?: (key: string) => string[]}).supportedValuesOf?.('timeZone') ?? [];
  } catch {
    all = [];
  }
  const preferred = preferredTimeZones.filter(zone => isValidTimeZone(zone)),
    rest = all
      .filter(zone => !preferred.includes(zone as (typeof preferred)[number]) && isValidTimeZone(zone))
      .sort((left, right) => left.localeCompare(right));
  return [...preferred, ...rest];
}

/** A readable label such as "America/Denver (GMT-7)". */
export function timeZoneLabel(timeZone: string, at = new Date()): string {
  if (!isValidTimeZone(timeZone)) return timeZone;
  try {
    const offset = new Intl.DateTimeFormat('en-US', {timeZone, timeZoneName: 'shortOffset'})
      .formatToParts(at)
      .find(part => part.type === 'timeZoneName')?.value;
    return offset ? `${timeZone.replaceAll('_', ' ')} (${offset})` : timeZone.replaceAll('_', ' ');
  } catch {
    return timeZone.replaceAll('_', ' ');
  }
}

/** The latest reporting date that is not in the future for any of these systems: the earliest of their current calendar dates. */
export function latestReportingDate(systemIds: readonly string[], now = new Date()): string {
  return (systemIds.length ? systemIds : [''])
    .map(id => calendarDateIn(now, complianceTimeZoneFor(id || undefined)))
    .reduce((earliest, date) => (date < earliest ? date : earliest));
}

/** The longest a temporary compliance exception may run, counted from the day it is recorded. */
export const exceptionMaximumYears = 1;

/**
 * The same calendar day `years` later (YYYY-MM-DD); 29 February becomes 28 February in a year without it.
 * Like calendarDateLabel, a value that is not a valid YYYY-MM-DD date (or a non-whole number of years) is
 * returned unchanged rather than turned into text such as '2027-undefined-NaN'.
 */
export function calendarDateYearsLater(date: string, years: number): string {
  const dayNumber = dayNumberOfCalendarDate(date);
  if (dayNumber === undefined || !Number.isInteger(years)) return date;
  const start = new Date(dayNumber * millisecondsPerDay),
    month = start.getUTCMonth() + 1,
    target = start.getUTCFullYear() + years,
    lastDay = new Date(Date.UTC(target, month, 0)).getUTCDate();
  return `${String(target).padStart(4, '0')}-${String(month).padStart(2, '0')}-${String(Math.min(start.getUTCDate(), lastDay)).padStart(2, '0')}`;
}
