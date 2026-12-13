import test from 'node:test';
import assert from 'node:assert/strict';
import {PDFDocument, StandardFonts} from 'pdf-lib';
import {readFileSync} from 'node:fs';
import {createReconciliationReportPdf, type ReconciliationReportInput} from '../app/reconciliation-report.ts';

const input: ReconciliationReportInput = {
  reportId: 'REC-TEST-001',
  generatedAtUtc: '2026-09-30T12:00:00.000Z',
  operator: 'DOMAIN\\operator',
  applicationVersion: '1.2.68',
  ruleSetVersion: '2026.09.30-1',
  informationSystem: 'System Alpha',
  mappedFolder: 'C:\\Evidence\\System Alpha',
  issues: [
    {
      id: '1',
      category: 'File Collision',
      severity: 'High',
      summary: 'A recorded filename appears in two active locations.',
      detail: 'Review both files and retain one authoritative copy.',
      path: 'Organizations/GOV/GOV SAAR/Example.pdf.zip',
      userId: 'u1'
    },
    {
      id: '2',
      category: 'Organization Conflict',
      severity: 'Medium',
      summary: 'Folder and record organizations differ.',
      detail: 'The organization folder is authoritative.',
      path: 'Organizations/LM/Example.pdf.zip'
    }
  ]
};

test('generates a readable reconciliation correction report', async () => {
  const bytes = await createReconciliationReportPdf(input),
    document = await PDFDocument.load(bytes);
  assert.ok(bytes.length > 2500);
  assert.ok(document.getPageCount() >= 1);
  assert.equal(document.getTitle(), 'Reconciliation Report REC-TEST-001');
  assert.equal(document.getAuthor(), 'DOMAIN\\operator');
});

test('generates a clean report when no issues were found', async () => {
  const bytes = await createReconciliationReportPdf({...input, reportId: 'REC-CLEAN-001', issues: []}),
    document = await PDFDocument.load(bytes);
  assert.ok(bytes.length > 2000);
  assert.equal(document.getTitle(), 'Reconciliation Report REC-CLEAN-001');
});

test('report text keeps accents and the field separator the reports draw, and only marks characters Helvetica cannot draw', async () => {
  const {drawableText} = await import('../app/pdf-drawable-text.ts');
  assert.equal(
    drawableText('avery@example.test · GOV'),
    'avery@example.test · GOV',
    'Duplicate Identity and Account State Conflict details join fields with a middle dot'
  );
  assert.equal(
    drawableText('Peña, José – Société’s “unit”'),
    'Peña, José – Société’s “unit”',
    'Latin-1 letters and typographic punctuation are kept'
  );
  assert.equal(drawableText('Jose\u0301'), 'José', 'decomposed accents are composed first');
  assert.equal(
    drawableText('ok ✓ 中 \u{1F600}'),
    'ok ? ? ?',
    'characters outside the font are still marked, one mark per character'
  );
  const document = await PDFDocument.create(),
    font = await document.embedFont(StandardFonts.Helvetica);
  let all = '';
  for (let code = 0x20; code <= 0xff; code++) all += String.fromCharCode(code);
  all += '€‚ƒ„…†‡ˆ‰Š‹ŒŽ‘’“”•–—˜™š›œžŸ';
  assert.doesNotThrow(() => font.encodeText(drawableText(all)), 'every kept character can be drawn');
  for (const path of [
    'app/reconciliation-report.ts',
    'app/compliance-report.ts',
    'app/application/organization-notice.ts'
  ]) {
    const source = readFileSync(new URL(`../${path}`, import.meta.url), 'utf8');
    assert.match(source, /import \{drawableText as ascii\} from '\.\.?\/pdf-drawable-text\.ts';/, path);
    assert.doesNotMatch(source, /\\x20-\\x7e/, path);
  }
});
