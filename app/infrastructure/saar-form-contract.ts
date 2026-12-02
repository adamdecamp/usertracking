import {saarStageKeys, type SaarFieldMap, type SaarStageKey} from '../domain/saar-stages.ts';
import {
  booleanValue,
  numberValue,
  objectValue,
  optionalString,
  RuntimeDecodeError,
  stringValue,
  type RuntimeDecoder
} from './runtime-decoders.ts';

/** The launcher's record of a system's blank DD 2875: its hash, when it was set up, and the signature map. */
export type SaarFormStatus =
  | {configured: false; problem?: string}
  | {configured: true; filename: string; sha256: string; size: number; saved: string; map: SaarFieldMap};

const context = 'DD 2875 form';

export function decodeSaarFieldMap(value: unknown, path: string): SaarFieldMap {
  const record = objectValue(value, context, path),
    map: SaarFieldMap = {};
  for (const [key, field] of Object.entries(record)) {
    if (!(saarStageKeys as readonly string[]).includes(key))
      throw new RuntimeDecodeError(context, `${path}.${key}`, 'a known signature stage');
    map[key as SaarStageKey] = stringValue(field, context, `${path}.${key}`, 300);
  }
  return map;
}

export const decodeSaarFormStatus: RuntimeDecoder<SaarFormStatus> = value => {
  const record = objectValue(value, context);
  if (!booleanValue(record.configured, context, '$.configured')) {
    const problem = optionalString(record, 'problem', context, 600);
    return problem ? {configured: false, problem} : {configured: false};
  }
  const sha256 = stringValue(record.sha256, context, '$.sha256', 64);
  if (!/^[0-9a-f]{64}$/.test(sha256)) throw new RuntimeDecodeError(context, '$.sha256', 'a SHA-256 hash');
  return {
    configured: true,
    filename: stringValue(record.filename, context, '$.filename', 180),
    sha256,
    size: numberValue(record.size, context, '$.size', 1, 25 * 1024 * 1024),
    saved: stringValue(record.saved, context, '$.saved', 40),
    map: decodeSaarFieldMap(record.map, '$.map')
  };
};
