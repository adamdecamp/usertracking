import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {dirname, join, resolve} from 'node:path';
import {fileURLToPath} from 'node:url';

// Every action the launcher's storage router answers has a line in the table of tests/PortableStartChecksTests.cs,
// which says whether the action is refused until the start-up checks of the system folder have passed ("share", or
// "rescan" when only a Full Rescan is), is let through by name ("exempt", or "guarded" when its handler refuses a
// change it would make in the system folder at once), or is not refused ("local"). The C# test checks each line against LauncherPolicy.
// This test searches the router's source, so an action added in the router's usual form, action == "name" in the
// condition of an if, fails here until it has a line in that table. unreadComparisons says which other forms it finds
// and which it misses.

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const read = (path: string): string => readFileSync(join(root, path), 'utf8');

/** The text between the parentheses of every `if (` in the source, on one line. */
function conditions(source: string): string[] {
  const found: string[] = [];
  for (const match of source.matchAll(/\bif \(/g)) {
    const start = match.index + match[0].length;
    let depth = 1;
    let end = start;
    for (; end < source.length && depth > 0; end++) {
      if (source[end] === '(') depth++;
      else if (source[end] === ')') depth--;
    }
    found.push(source.slice(start, end - 1).replace(/\s+/g, ' '));
  }
  return found;
}

const names = (text: string): string[] => [...text.matchAll(/\baction == "([^"]+)"/g)].map(match => match[1] ?? '');

/**
 * Some other ways C# can compare the action with a name, which names() does not read: String.Equals and .Equals called
 * on the action or with it first, the name written first, a switch statement, "is" and "!=". The router may use none of
 * them. This is a search of the text, not a C# parser, so other shapes are not found: a name held in a constant or a
 * list, a copy of the action in another variable, or a helper in another file. An action routed in such a way passes
 * here without a line in the table. What is missed is that line, not the refusal: LauncherPolicy.StartChecksGated
 * refuses a POST or DELETE action it does not know until the checks have passed.
 */
function unreadComparisons(source: string): string[] {
  return [
    ...source.matchAll(
      /String\.Equals\(\s*action\s*,|\baction\s*\.Equals\(|"\s*[=!]=\s*action\b|\bswitch \(\s*action\b|\baction is\b|\baction != "/g
    )
  ].map(match => match[0]);
}

/** "action|METHOD" for every action and method the router's conditions name. */
function routed(): string[] {
  const routes: string[] = [];
  const program = read('portable-launcher/Program.cs');
  const named = new Set<string>();
  for (const condition of conditions(program)) {
    const actions = names(condition);
    if (actions.length === 0) continue;
    for (const action of actions) named.add(action);
    const methods = [...condition.matchAll(/parts\[0\] == "([A-Z]+)"/g)].map(match => match[1] ?? '');
    assert.ok(methods.length > 0, `the router names a method with every action: ${condition}`);
    for (const action of actions) for (const method of methods) routes.push(`${action}|${method}`);
  }
  // An action compared anywhere else in the router (a switch, a table, a helper) is a shape this test cannot read.
  assert.deepEqual(
    names(program).filter(action => !named.has(action)),
    [],
    'every action the router compares is in the condition of an if'
  );
  assert.deepEqual(unreadComparisons(program), [], 'the router compares the action only as action == "name"');
  assert.equal(
    [...program.matchAll(/action\.StartsWith\("([^"]+)"/g)].filter(match => match[1] !== 'lease-').length,
    1,
    'the only group of actions the router hands on by its prefix is new-saar-'
  );

  const newSaars = read('portable-launcher/PortableNewSaarFiles.cs');
  const handedOn = new Set<string>();
  assert.deepEqual(
    unreadComparisons(newSaars),
    [],
    'the New SAARs router compares the action only as action == "name"'
  );
  for (const condition of conditions(newSaars)) {
    const actions = names(condition);
    if (actions.length === 0) continue;
    for (const action of actions) handedOn.add(action);
    const method = /^get && /.test(condition) ? 'GET' : /^post && /.test(condition) ? 'POST' : '';
    assert.ok(method, `the New SAARs router names a method with every action: ${condition}`);
    for (const action of actions) routes.push(`${action}|${method}`);
  }
  assert.deepEqual(
    names(newSaars).filter(action => !handedOn.has(action)),
    [],
    'every New SAARs action is in the condition of an if'
  );
  return routes;
}

/** The lines of the C# table: "action|METHOD|class". */
function classified(): string[] {
  const source = read('tests/PortableStartChecksTests.cs');
  const table = /StartChecksActionTable =\s*\{([\s\S]*?)\n {4}\};/.exec(source);
  assert.ok(table, 'tests/PortableStartChecksTests.cs holds the table of actions');
  return [...(table[1] ?? '').matchAll(/"([a-z-]+\|[A-Z]+\|[a-z]+)"/g)].map(match => match[1] ?? '');
}

test('every action of the launcher is classified for the start-up checks', () => {
  const routes = routed();
  const rows = classified();
  assert.ok(routes.length >= 90, `the router's actions were read from its source (${routes.length})`);
  assert.equal(new Set(routes).size, routes.length, 'the router answers each action and method in one place');

  const known = new Set(rows.map(row => row.slice(0, row.lastIndexOf('|'))));
  assert.equal(known.size, rows.length, 'no action and method has two lines in the table');
  assert.deepEqual(
    routes.filter(route => !known.has(route)),
    [],
    'an action of the launcher has no line in StartChecksActionTable (tests/PortableStartChecksTests.cs): say whether it writes the system folder'
  );
  assert.deepEqual(
    [...known].filter(route => !routes.includes(route)),
    [],
    'StartChecksActionTable lists an action the launcher no longer answers'
  );
  for (const row of rows)
    assert.match(row, /\|(share|rescan|guarded|exempt|local)$/, `${row} has one of the five classes`);
});

test('a comparison of the action that the route reader cannot read is found', () => {
  for (const shape of [
    'if (String.Equals(action, "added-later", StringComparison.Ordinal))',
    'if (String.Equals(\n    action,\n    "added-later"))',
    'if (action.Equals("added-later"))',
    'if ("added-later" == action)',
    'switch (action) { case "added-later": break; }',
    'if (action is "added-later")',
    'if (action != "added-later")'
  ])
    assert.equal(unreadComparisons(shape).length, 1, shape);
  assert.deepEqual(unreadComparisons('if (action == "select" && parts[0] == "POST")'), []);
});

test('the start-up checks refuse a request before the launcher carries it out', () => {
  const program = read('portable-launcher/Program.cs');
  const refusal = program.indexOf(
    'if (await RefuseForStartChecks(stream, systemId, action, parts[0], target, leaseSession))'
  );
  const first = program.indexOf('action == "select" && parts[0] == "POST"');
  assert.ok(refusal > 0 && first > refusal, 'the refusal is asked before the first action is looked at');
  assert.equal(program.split('RefuseForStartChecks(').length - 1, 1, 'the refusal is asked in one place');

  const gate = read('portable-launcher/PortableStartChecksGuard.cs');
  const body = /async Task<bool> RefuseForStartChecks\([\s\S]*?\n {4}\}/.exec(gate)?.[0] ?? '';
  // The handlers of a Sync read "full" with QueryValue, which finds the same value as OptionalQueryValue.
  assert.match(body, /LauncherPolicy\.StartChecksGated\(action, method, OptionalQueryValue\(target, "full"\)\)/);
  assert.match(body, /storage\.StartChecksRefusalText\(systemId\)/);
  assert.match(body, /await RespondStartChecksRefusal\(stream, refusal\)/);
  assert.match(gate, /Task RespondStartChecksRefusal\([\s\S]{0,120}?Respond\(\s*stream,\s*409,/);
  // A refusal by the handler is answered the same way, before the error is reported as a failed operation.
  const caught = program.indexOf('if (AnswerStartChecksRefusal(stream, systemId, action, recoveryRunId, ex))');
  const reported = program.indexOf('"Windows launcher storage operation "');
  assert.ok(caught > first && reported > caught, 'a refusal by the handler is answered before it is reported');
});

test('a handler that changes a file in the system folder at once asks for the start-up checks first', () => {
  const storage = read('portable-launcher/PortableStorage.cs');
  for (const handler of [
    'ArchiveEvidence',
    'MoveEvidenceToRework',
    'UnarchiveEvidence',
    'OrganizeEvidence',
    'NormalizeEvidenceFilename',
    'RelabelUserEvidence'
  ]) {
    const body = new RegExp(`\\n {4}public string ${handler}\\([\\s\\S]*?\\n {4}\\}`).exec(storage)?.[0] ?? '';
    assert.equal(body.split('RecoverTransactionsForChange(systemId, root);').length, 2, handler);
    assert.doesNotMatch(body, /\bRecoverTransactions\(/, handler);
    const before = body.slice(0, body.indexOf('RecoverTransactionsForChange('));
    assert.doesNotMatch(before, /File\.(Move|Delete|Write)|CreateDirectory|BeginTransaction|AtomicWrite/, handler);
  }
});
