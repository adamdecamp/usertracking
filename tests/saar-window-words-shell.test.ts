import assert from 'node:assert/strict';
import test from 'node:test';
import {readSource} from './support/read-source.ts';

// SAAR Requests window: plain names for each button, one result line per region, and a wider window shell.

const read = (path: string) => readSource(new URL(path, import.meta.url), 'utf8'),
  component = (name: string) => read(`../app/components/${name}`),
  list = component('SaarRequests.tsx'),
  actions = component('SaarRequestPanel.tsx'),
  drafts = component('SaarAccountCreationDrafts.tsx'),
  intake = component('SaarBatchIntake.tsx'),
  css = read('../app/globals.css').replace(/\/\*[\s\S]*?\*\//g, '');

test('the SAAR buttons say what they do with one signed PDF, and the old names are gone', () => {
  assert.match(list, />Start from Signed SAARs…<\/button>/);
  assert.match(list, />Add Signed Copies…<\/button>/);
  assert.match(actions, /\{busy==='copy'\?'Adding…':'Add Signed Copy…'\}/);
  assert.match(actions, /\?'File on User Record…':'Add User and File SAAR…'/);
  for (const source of [list, actions, drafts, intake])
    assert.doesNotMatch(
      source,
      /Received SAAR|Returned SAAR|Returned Copy|Return Email|File Completed SAAR|Prepare Outlook Draft|Prepare Follow-up|Prepare Draft|Send for Account Creation|Existing User/
    );
  // Each draft button names the signature it asks for with the stage's full label, and only the clicked one is busy.
  assert.match(
    actions,
    /:`\$\{followUp\?'Draft Follow-up':'Draft Email'\} for \$\{saarStageLabels\[stage\]\} signature`/
  );
  assert.match(actions, /\{busy==='draft'\?'Preparing…':draftLabel\(stage,followUp\)\}/);
  assert.match(drafts, /`\$\{followUp\?'Draft Follow-up':'Draft Email'\} \(\$\{batch\.requests\.length\} SAAR/);
  assert.match(actions, /aria-label=\{`Open copy \$\{item\.copy\}`\}/);
  // The last email line names its stage, because the Stage select can point at another one.
  assert.match(
    actions,
    /\{last\.stage==='accountCreated'\?'Last account creation email':`Last email for \$\{saarStageLabels\[last\.stage\]\} signature`\}: \{new Date\(last\.at\)\.toLocaleDateString\(\)\} to \{last\.to\}\./
  );
  assert.doesNotMatch(actions, /Last email: /);
  assert.match(actions, /'The account creator signs Part IV "Created By" and returns it\.'/);
  assert.match(drafts, /batch\.organization\?`\$\{batch\.organization\} \(system owner\)`:'System owner'/);
});

test('the messages say what happened and what comes next, without promising more than the code does', () => {
  assert.match(
    list,
    /`Started the SAAR request for \$\{saarRequestLabel\(request\)\}\. Next: the requester's signature\.\$\{linked\.message\}`/
  );
  assert.match(
    list,
    /`Cancelled the SAAR request for \$\{saarRequestLabel\(ended\)\}\.\$\{withUser\?\.message\?\?''\}`/
  );
  assert.match(list, /'File the completed SAAR on the user record first\.'/);
  // A batch shows its successes in green and its failures in red: none added or started is only an error.
  assert.match(
    list,
    /if\(added\)setMessage\(`Added \$\{added\} of \$\{files\.length\} signed cop\$\{files\.length===1\?'y':'ies'\}\.`\);if\(added<files\.length\)setError\(`\$\{files\.length-added\} not added; see Each file below\.`\)/
  );
  assert.match(
    list,
    /if\(started\)setMessage\(`Started \$\{started\} of \$\{result\.outcomes\.length\} SAAR request\$\{result\.outcomes\.length===1\?'':'s'\}\.`\);if\(started<result\.outcomes\.length\)setError\(`\$\{result\.outcomes\.length-started\} not started; see Each file below\.`\)/
  );
  assert.doesNotMatch(list, /;setMessage\(`(?:Added|Started) \$\{(?:added|started)\}/);
  // Copies are removed by a best-effort cleanup after the request ends, so the warning says "later".
  assert.match(
    actions,
    /it cannot be reopened\. Its in-progress copies are removed later from <code>System\\SAAR In Progress<\/code>/
  );
  assert.match(actions, /aria-describedby="saar-cancel-effect"/);
  assert.match(list, /<span id="saar-still-needed">Still needed:<\/span><ul aria-labelledby="saar-still-needed">/);
  // A signed SAAR with every mapped signature, or none mapped, still reads correctly.
  assert.match(list, /\|\|'nothing mapped'\}/);
  assert.match(
    list,
    /received\.next==='complete'\?'Every mapped signature is present\.':`Next: \$\{saarStageLabels\[received\.next\]\}\.`/
  );
  assert.match(list, /Check the fields RAPTOR read, choose the account type, then start\./);
  assert.match(intake, /Check each row, then start\. Files that cannot start are left out with the reason\./);
  assert.match(
    read('../app/application/saar-batch-returns.ts'),
    /who has no open SAAR request\. Use Start from Signed SAARs for it\./
  );
});

test('a missing form and a form that could not be read are told apart, and loading is not either', () => {
  assert.match(
    list,
    /`This system has no \$\{problems\.length\?'usable ':''\}DD 2875 form\. Set it up in System Tools > DD 2875 Form\. \$\{formUnreadEffect\}`/
  );
  assert.match(
    list,
    /`\$\{failure\(caught,'The DD 2875 form status could not be read\.'\)\} \$\{formUnreadEffect\} Close and reopen SAAR Requests to try again\.`/
  );
  assert.match(
    list,
    /const formUnreadEffect='Until then RAPTOR cannot read signed SAARs or draft any SAAR email; you can still start a request\.';/
  );
  assert.match(
    read('../app/user-guide/page.tsx'),
    /Requests can start requests but cannot read signed SAARs or draft any SAAR email\./
  );
  assert.match(list, /'Reading the DD 2875 form…'/);
  assert.match(list, /DD 2875 form problems \(fix in System Tools &gt; DD 2875 Form\):/);
  assert.match(actions, /disabled=\{off\|\|formMissing\|\|!to\.trim\(\)\}/);
});

test('Follow Up shows only once an email has gone out, in the list and in the summary', () => {
  assert.match(
    list,
    /followUpShown=\(request:SaarRequest\)=>saarFollowUpDue\(request,today\)&&!!lastSaarDraftForStage\(request\)/
  );
  assert.match(list, /\{followUpShown\(request\)&&<><br\/><small className="saar-follow-up"/);
  assert.match(list, /saarQueueSummary\(requests,today,stageLabel,\{waitingOn,followUpDue:followUpShown\}\)/);
  assert.doesNotMatch(list, /\{saarFollowUpDue\(request,today\)&&/);
  // Before any account creation email, the status says it is ready to send, not that someone else has it.
  assert.match(
    list,
    /`Ready to send to \$\{request\.delegatedTo\.organization\} for account creation`:'Ready for account creation'/
  );
  assert.match(
    list,
    /stage==='accountCreated'\?'Waiting on account creation':`Waiting on \$\{saarStageLabels\[stage\]\} signature`/
  );
  assert.match(list, /<th scope="col">Days at Stage<\/th>/);
});

test('the window shell: wider, no eyebrow or intro, one result line per region with errors in red', () => {
  assert.match(read('../app/page.tsx'), /modal==='saar-requests'\?'saar-modal':''/);
  assert.match(css, /\.saar-modal\{width:min\(1080px,100%\)\}/);
  assert.match(list, /<section className="saar-requests" aria-label="SAAR Requests"><h2>SAAR Requests<\/h2>/);
  assert.doesNotMatch(list, /className="eyebrow"|Signers sign in their own PDF reader/);
  for (const source of [list, actions, drafts]) {
    assert.doesNotMatch(source, /restore-warning|StatusLine/);
    assert.match(source, /<DialogMessage message=\{/);
  }
  // Some filed SAARs can link while others fail: both results show.
  assert.match(list, /<DialogMessage message=\{windowMessage\}\/>\{error&&<DialogMessage message=\{windowError\}\/>\}/);
  assert.match(
    list,
    /<details className="saar-batch-outcomes"><summary>Each file \(\{eachFile\.length\}\)<\/summary>/,
    'the per-file results are folded under the result line'
  );
  assert.doesNotMatch(list, /<details className="saar-batch-outcomes" open/);
  // An error that ends an action early still replaces the window's earlier result.
  for (const early of [
    /if\(!evidence\)\{clearResult\(\);setError\('File the completed SAAR on the user record first\.'\);return\}/,
    /catch\(caught\)\{clearResult\(\);setError\(failure\(caught,'The SAAR request could not be closed\.'\)\);return\}/,
    /catch\(caught\)\{clearResult\(\);setError\(failure\(caught,'The SAAR request could not be cancelled\.'\)\);return false\}/
  ])
    assert.match(list, early);
  assert.match(
    list,
    /const clearResult=\(\)=>\{setError\(''\);setMessage\(''\);setReceivedOutcomes\(undefined\);setReturnedOutcomes\(undefined\)\};/
  );
});

test('the SAAR classes have rules, drawn with the colour tokens so dark mode follows', () => {
  for (const rule of [
    /\.saar-request-start,\.saar-batch-intake,\.saar-account-creation,\.saar-queue\{margin-top:16px;padding-top:12px;border-top:1px solid var\(--rule\)\}/,
    /\.saar-follow-up\{color:var\(--due\);font-weight:700\}/,
    /\.saar-panel\{position:sticky;top:0;max-height:calc\(90vh-56px\);overflow-y:auto;padding:2px 4px 2px 20px;border-left:1px solid var\(--rule\)\}/,
    /\.saar-panel-section\{margin-top:12px;padding-top:12px;border-top:1px solid var\(--rule\)\}/,
    /\.saar-request-table tr\.selected>th\{box-shadow:inset 3px 0 0 var\(--action\)\}/,
    /\.saar-batch-outcomes\{/
  ])
    assert.match(css, rule);
  const saarRules = css.match(/\.saar-[^{]*\{[^}]*\}/g) ?? [];
  assert.ok(saarRules.length > 0);
  for (const rule of saarRules) assert.doesNotMatch(rule, /#[0-9a-f]{3,8}\b/i, rule);
});
