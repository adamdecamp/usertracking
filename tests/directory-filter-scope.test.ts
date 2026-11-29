import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';

const page=readFileSync(new URL('../app/page.tsx',import.meta.url),'utf8');

test('a remembered Directory filter the selected system does not offer counts as All',()=>{
 assert.match(page,/\[orgFilterChoice,setOrgFilter\]=useState\('All organizations'\)/);
 assert.match(page,/const orgFilter=orgFilterChoice==='All organizations'\|\|orgs\.includes\(orgFilterChoice\)\?orgFilterChoice:'All organizations'/);
 assert.match(page,/affiliationFilter=affiliationFilterChoice==='All affiliated organizations'\|\|affiliatedOrganizations\.some\(/);
 assert.match(page,/privTypeFilter=privTypeFilterChoice==='All privileged user types'\|\|privilegedTypes\.some\(type=>privilegedTypeMatches\(type,privTypeFilterChoice\)\)/);
 // The choice itself is remembered, so it applies again on a system that offers it.
 assert.match(page,/orgFilter:orgFilterChoice,affiliationFilter:affiliationFilterChoice,roleFilter,privTypeFilter:privTypeFilterChoice/);
 // The effective values are defined after the option lists and before the Directory filters use them.
 assert.ok(page.indexOf('const orgFilter=')>page.indexOf('privilegedTypes=useMemo(')&&page.indexOf('const orgFilter=')<page.indexOf('const visible=useMemo('));
 assert.match(page,/artifactFilter=artifactFilterChoice==='All artifacts'\|\|evidenceKindsFor\(effectiveSelected\)\.includes\(artifactFilterChoice\)\?artifactFilterChoice:'All artifacts'/,'another system’s custom type counts as All');
 assert.match(page,/artifactFilter:artifactFilterChoice,rowsPerPage/);
});