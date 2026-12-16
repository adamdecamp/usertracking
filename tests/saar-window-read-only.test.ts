import assert from 'node:assert/strict';
import test from 'node:test';
import {readSource} from './support/read-source.ts';

// SAAR Requests for Read-Only Access is a status table only: one line of who the open requests wait on, then Person,
// Organization, Status and Days at Stage. No panel, no buttons, and none of the contact, access or request details.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8'),
  component = (name: string) => read(`../app/components/${name}`),
  list = component('SaarRequests.tsx'),
  status = component('SaarStatusTable.tsx'),
  guide = read('../app/user-guide/page.tsx');

test('Read-Only Access gets the status table, and Full Access keeps the list and panes', () => {
  assert.match(
    list,
    /\{!canWrite&&<SaarStatusTable requests=\{shown\} total=\{requests\.length\} queue=\{queue\} waitingOn=\{waitingOn\} followUpShown=\{followUpShown\} today=\{today\}\/>\}/
  );
  assert.match(list, /\{canWrite&&!formOpen&&!panes&&queue\.length>0&&<ul className="saar-queue"/);
  assert.match(list, /\{canWrite&&!formOpen&&<div className=\{panes\?'saar-panes':undefined\}>/);
  // The Show closed and cancelled checkbox stays in the window bar, the one control Read-Only Access has.
  const barStart = list.indexOf('{!formOpen&&<div className="directory-actions">'),
    bar = list.slice(barStart, list.indexOf('</div>)}', barStart));
  assert.match(bar, /<label data-ignore-unsaved><input type="checkbox" checked=\{showEnded\}/);
  assert.match(bar, /Show closed and cancelled<\/label>/);
  for (const button of ['Start SAAR Request…', 'Start from Signed SAARs…', 'Add Signed Copies…'])
    assert.match(bar, new RegExp(`\\{canWrite&&[^]*?${button}`), `${button} needs Full Access`);
});

test('the status table has four columns with the name alone, so the Organization is not shown twice', () => {
  assert.match(
    status,
    /<thead><tr><th scope="col">Person<\/th><th scope="col">Organization<\/th><th scope="col">Status<\/th><th scope="col">Days at Stage<\/th><\/tr><\/thead>/
  );
  assert.match(
    status,
    /<th scope="row">\{saarPersonName\(request\)\}<\/th><td>\{request\.person\.organization\}<\/td><td>\{waitingOn\(request\)\}<\/td>/
  );
  assert.doesNotMatch(status, /saarRequestLabel/);
  assert.match(
    status,
    /\{request\.status==='open'\?daysAtSaarStage\(request,today\):'—'\}\{followUpShown\(request\)&&/
  );
  assert.match(status, /className="saar-follow-up"/);
});

test('one line says who the open requests wait on', () => {
  assert.match(
    status,
    /\{queue\.length>0&&<p className="saar-queue">Open requests: \{queue\.map\(line=>`\$\{line\.waitingOn\} \$\{line\.count\}\$\{line\.followUps>0\?` \(\$\{line\.followUps\} due a follow-up\)`:''\}`\)\.join\(' · '\)\}<\/p>\}/
  );
  assert.doesNotMatch(status, /<ul|<li/);
});

test('Read-Only Access sees no panel, no button and no contact, access or request details', () => {
  for (const pattern of [
    /<button/,
    /onClick/,
    /<SaarRequestPanel/,
    /aria-current/,
    /data-request-id/,
    /\.email/,
    /designation/,
    /MIL \/ CIV \/ CTR/,
    /accountType/,
    /privilegedTypes/,
    /delegatedTo/,
    /\.created\b/,
    /createdBy/,
    /Started/,
    /endReason/,
    /\.ended\b/,
    /history|drafts|copies/,
    /justification/
  ])
    assert.doesNotMatch(status, pattern, `the Read-Only table must not show ${pattern}`);
  // Nothing but the table and the summary line: no templates read, no saving, no Outlook.
  assert.doesNotMatch(status, /send|onSave|templates|Outlook/);
});

test('the User Guide says what Read-Only Access sees', () => {
  assert.match(guide, /Read-Only Access shows status only: one line with how many open requests are at each stage/);
  assert.match(guide, /<b>Show closed and cancelled<\/b> adds the requests that have ended\./);
});
