/**
 * Color schemes. globals.css defines two color ramps, the navy brand ramp (--brand-50 … --brand-900) and its tinted
 * gray ramp (--tone-50 … --tone-950); every brand color in the app comes from them. With no scheme the app shows
 * the default navy. A scheme sets those ramp variables to the same colors moved to another hue, keeping each step's
 * lightness so text contrast and the light/dark relationships stay the same. The status colors (ok, due, bad,
 * exception) are not on the ramps and never change, so their meaning is the same in every scheme.
 */
export const rampColors = [
  {name: 'brand-50', hex: 'eef3f9'},
  {name: 'brand-100', hex: 'dee7f2'},
  {name: 'brand-200', hex: 'c1d2e6'},
  {name: 'brand-300', hex: '90add0'},
  {name: 'brand-400', hex: '6388b6'},
  {name: 'brand-500', hex: '42699a'},
  {name: 'brand-600', hex: '2f5079'},
  {name: 'brand-700', hex: '1f3651'},
  {name: 'brand-800', hex: '15263a'},
  {name: 'brand-900', hex: '0c151f'},
  {name: 'tone-50', hex: 'f5f6f7'},
  {name: 'tone-100', hex: 'ebedef'},
  {name: 'tone-150', hex: 'e1e4e8'},
  {name: 'tone-200', hex: 'd3d8de'},
  {name: 'tone-300', hex: 'bec4cb'},
  {name: 'tone-400', hex: '8b939c'},
  {name: 'tone-500', hex: '6c747f'},
  {name: 'tone-600', hex: '535b65'},
  {name: 'tone-700', hex: '3f4750'},
  {name: 'tone-800', hex: '2b323b'},
  {name: 'tone-850', hex: '1e242c'},
  {name: 'tone-900', hex: '161b22'},
  {name: 'tone-950', hex: '0e1116'}
] as const;

/** The main brand color (--brand-700, the header and main buttons), which every scheme is measured against. */
export const mainBrandColor = '1f3651';
const brandHue = 213,
  brandSaturation = 0.44;

export type ColorScheme = {id: string; label: string; description: string; hue: number; saturation: number};
export const defaultColorSchemeId = 'navy';
/** Hues avoid red and amber, which mean "problem" and "warning" throughout the app. */
const defaultColorScheme: ColorScheme = {
  id: 'navy',
  label: 'Official Navy',
  description: 'The default colors.',
  hue: brandHue,
  saturation: 1
};
export const colorSchemes: readonly ColorScheme[] = [
  defaultColorScheme,
  {id: 'green', label: 'R.A.P.T.O.R. Green', description: 'The earlier forest green.', hue: 157, saturation: 1.15},
  {id: 'teal', label: 'Teal', description: 'Blue-green.', hue: 186, saturation: 1},
  {id: 'slate', label: 'Slate Gray', description: 'Muted, nearly gray.', hue: 212, saturation: 0.25},
  {id: 'purple', label: 'Purple', description: 'Violet headers and accents.', hue: 268, saturation: 0.9}
];

export type ColorSchemeChoice = {id: string; custom?: string};
/** Version 2 started with the navy default. Version 1 saved the old green default on every start, so it is only
 * carried over when it holds a scheme someone actually picked. */
export const colorSchemeStorageKey = 'raptor-color-scheme-v2';
export const legacyColorSchemeStorageKey = 'raptor-color-scheme-v1';

/** The saved choice: version 2 when present, otherwise a version 1 choice other than the old green default. */
export function storedColorSchemeChoice(read: (key: string) => string | null): ColorSchemeChoice {
  const current = read(colorSchemeStorageKey);
  if (current !== null) return parseColorSchemeChoice(current);
  const legacy = parseColorSchemeChoice(read(legacyColorSchemeStorageKey));
  return legacy.id === 'raptor' ? {id: defaultColorSchemeId} : legacy;
}

type Hsl = {h: number; s: number; l: number};
function toHsl(hex: string): Hsl {
  const r = parseInt(hex.slice(0, 2), 16) / 255,
    g = parseInt(hex.slice(2, 4), 16) / 255,
    b = parseInt(hex.slice(4, 6), 16) / 255,
    max = Math.max(r, g, b),
    min = Math.min(r, g, b),
    l = (max + min) / 2;
  if (max === min) return {h: 0, s: 0, l};
  const d = max - min,
    s = l > 0.5 ? d / (2 - max - min) : d / (max + min),
    h = max === r ? (g - b) / d + (g < b ? 6 : 0) : max === g ? (b - r) / d + 2 : (r - g) / d + 4;
  return {h: h * 60, s, l};
}
function toHex({h, s, l}: Hsl) {
  const a = s * Math.min(l, 1 - l),
    channel = (n: number) => {
      const k = (n + h / 30) % 12,
        value = l - a * Math.max(-1, Math.min(k - 3, 9 - k, 1));
      return Math.round(Math.max(0, Math.min(1, value)) * 255)
        .toString(16)
        .padStart(2, '0');
    };
  return `#${channel(0)}${channel(8)}${channel(4)}`;
}

/** A custom color becomes a scheme with its hue and its saturation relative to the main brand color. */
export function customColorScheme(color: string): ColorScheme | undefined {
  const hex = /^#?([0-9a-f]{6})$/i.exec(color.trim())?.[1]?.toLowerCase();
  if (!hex) return undefined;
  const {h, s} = toHsl(hex),
    picked = Math.round(h),
    hue = allowedHue(picked);
  // A gray has no hue to move, so it is never reported as adjusted.
  return {
    id: 'custom',
    label: 'Custom',
    description: hue !== picked && s > 0 ? `Built from #${hex}, moved off red and amber.` : `Built from #${hex}.`,
    hue,
    saturation: Math.max(0, Math.min(1.6, s / brandSaturation))
  };
}

/** Red and amber mean "problem" and "warning", so brand colors stay between these hues (yellow-green through magenta). */
export const allowedHueRange = {from: 70, to: 300} as const;
/** The hue itself when allowed; otherwise the nearer edge of the allowed range, measured around the color wheel. */
export function allowedHue(hue: number) {
  const value = ((hue % 360) + 360) % 360,
    {from, to} = allowedHueRange;
  if (value >= from && value <= to) return value;
  const toFrom = value < from ? from - value : from + 360 - value,
    toTo = value > to ? value - to : value + 360 - to;
  return toFrom <= toTo ? from : to;
}

/** The color one ramp color takes in a scheme: same lightness, the scheme's hue offset, and scaled saturation. */
export function schemeColor(scheme: ColorScheme, brand: string) {
  const {h, s, l} = toHsl(brand);
  return toHex({
    h: (((h - brandHue + scheme.hue) % 360) + 360) % 360,
    s: Math.max(0, Math.min(1, s * scheme.saturation)),
    l
  });
}

/** The CSS variables a scheme sets; the default navy sets none, so the stylesheet's own colors show. */
export function schemeVariables(scheme: ColorScheme): Record<string, string> {
  if (scheme.id === defaultColorSchemeId) return {};
  return Object.fromEntries(rampColors.map(({name, hex}) => [`--${name}`, schemeColor(scheme, hex)]));
}

export function resolveColorScheme(choice: ColorSchemeChoice | null | undefined): ColorScheme {
  if (choice?.id === 'custom' && choice.custom) {
    const custom = customColorScheme(choice.custom);
    if (custom) return custom;
  }
  return colorSchemes.find(scheme => scheme.id === choice?.id) ?? defaultColorScheme;
}

/** Reads a saved choice; anything unexpected falls back to the default navy. */
export function parseColorSchemeChoice(raw: string | null): ColorSchemeChoice {
  try {
    const value = raw ? (JSON.parse(raw) as {id?: unknown; custom?: unknown}) : null;
    if (value && typeof value.id === 'string' && value.id.length <= 40)
      return {
        id: value.id,
        ...(typeof value.custom === 'string' && value.custom.length <= 9 ? {custom: value.custom} : {})
      };
  } catch {}
  return {id: defaultColorSchemeId};
}

/** Applies a scheme to the page by setting (or clearing) the ramp color variables on the root element. */
export function applyColorScheme(
  scheme: ColorScheme,
  root: {style: {setProperty(name: string, value: string): void; removeProperty(name: string): string}}
) {
  const variables = schemeVariables(scheme);
  for (const {name: ramp} of rampColors) {
    const name = `--${ramp}`,
      value = variables[name];
    if (value) root.style.setProperty(name, value);
    else root.style.removeProperty(name);
  }
}
