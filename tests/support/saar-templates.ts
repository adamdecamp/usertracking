import type {SaarFieldMap} from '../../app/domain/saar-stages.ts';
import type {SaarTemplate, SaarTemplateSet} from '../../app/domain/saar-templates.ts';

/** A synthetic stored template; its blank's signature fields default to none, so only its map decides a match. */
export function saarTemplate(map: SaarFieldMap, change: Partial<SaarTemplate> = {}): SaarTemplate {
  return {
    id: 'blank',
    label: '',
    filename: 'DD2875_Blank.pdf',
    sha256: 'a'.repeat(64),
    size: 1000,
    saved: '2026-12-01T00:00:00.000Z',
    map,
    fields: [],
    ...change
  };
}

/** A system that keeps one DD 2875 template with this map, as every system did before several were allowed. */
export function oneSaarTemplate(map: SaarFieldMap): SaarTemplateSet {
  return {templates: [saarTemplate(map)], defaultId: 'blank'};
}
