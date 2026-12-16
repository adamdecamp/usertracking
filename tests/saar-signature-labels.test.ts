import assert from 'node:assert/strict';
import test from 'node:test';
import {PDFDocument, PDFHexString, PDFString, StandardFonts, type PDFPage} from 'pdf-lib';
import {analyzeSaarForm, saarFieldChoiceLabel} from '../app/application/saar-form-setup.ts';
import {saarReadBase} from '../app/application/saar-read-result.ts';
import {readSaarCopyForm} from '../app/application/saar-routing.ts';
import {
  laterChangeSignatureRow,
  partIvSignatureColumn,
  signatureFieldLabel,
  type PositionedText
} from '../app/domain/saar-signature-labels.ts';
import {nextSaarStage, saarStageOrder, suggestSaarFieldMap, suggestedSaarStage} from '../app/domain/saar-stages.ts';
import type {SaarTemplate, SaarTemplateSet} from '../app/domain/saar-templates.ts';
import {officialEmailFromText, readSaarFormFields, readSaarSignatureFields} from '../app/saar-form-utils.ts';
import {saarTemplate} from './support/saar-templates.ts';

const run = (text: string, x: number, y: number, width = text.length * 4): PositionedText => ({text, x, y, width});

test('the label is the nearest printed line above the box, joined when it is split over two lines', () => {
  const items = [
    run('21. ORGANIZATION SECURITY MANAGER', 352, 634),
    run('DIGITAL SIGNATURE', 352, 624),
    run('22. DIGITAL SIGNATURE OF XYZ PROGRAM MANAGER (Or Delegate)', 295, 598),
    run('23. SIGNATURE OF XYZ', 102, 569),
    run('ISSM/O', 102, 559),
    run('20. DATE', 20, 624, 30)
  ];
  assert.deepEqual(signatureFieldLabel(items, {x: 352, y: 611, width: 230, height: 12}), {
    label: '21. ORGANIZATION SECURITY MANAGER DIGITAL SIGNATURE',
    row: '21. ORGANIZATION SECURITY MANAGER 20. DATE DIGITAL SIGNATURE'
  });
  assert.equal(
    signatureFieldLabel(items, {x: 295, y: 582, width: 288, height: 12})?.label,
    '22. DIGITAL SIGNATURE OF XYZ PROGRAM MANAGER (Or Delegate)',
    'a label 26 points higher belongs to the box above, not this one'
  );
  assert.equal(
    signatureFieldLabel(items, {x: 102, y: 547, width: 150, height: 12})?.label,
    '23. SIGNATURE OF XYZ ISSM/O'
  );
  assert.equal(
    signatureFieldLabel(items, {x: 20, y: 300, width: 100, height: 12}),
    undefined,
    'nothing printed just above'
  );
  assert.equal(signatureFieldLabel([run('FAR AWAY', 352, 700)], {x: 352, y: 611, width: 230, height: 12}), undefined);
  assert.equal(
    signatureFieldLabel([run('LEFT COLUMN', 20, 625, 60)], {x: 352, y: 611, width: 230, height: 12}),
    undefined,
    'words that are not over the box are not its label'
  );
});

test('a label printed in the cell beside the box wins over the line above, which belongs to the block before', () => {
  const items = [
    // The block above: its label runs over this box's top.
    run('22. DIGITAL SIGNATURE OF XYZ PROGRAM MANAGER (Or Delegate)', 22, 598, 262),
    // This box's own label, in the cell to its left, with pdf.js splitting "ISSM/O" into touching runs.
    run('23. SIGNATURE OF', 22, 569, 74),
    run('XYZ', 35, 559, 12),
    run('I', 50, 559, 2),
    run('SSM/O', 52, 559, 26),
    // The next cell on the same line, right of the box.
    run('24. ORGANIZATION/DEPARTMENT', 265, 570, 124),
    // A cell further left on a label line that runs into the box.
    run('20. SECURITY MANAGER EMAIL', 23, 634, 130),
    run('21. ORGANIZATION', 266, 634, 75),
    run('SECURITY MANAGER', 344, 634, 84),
    run('DIGITAL SIGNATURE', 266, 624, 81)
  ];
  assert.equal(
    signatureFieldLabel(items, {x: 102, y: 547, width: 150, height: 30})?.label,
    '23. SIGNATURE OF XYZ ISSM/O'
  );
  assert.equal(
    signatureFieldLabel(items, {x: 352, y: 611, width: 230, height: 22})?.label,
    '21. ORGANIZATION SECURITY MANAGER DIGITAL SIGNATURE'
  );
});

test('a Part IV column is read from the label; modification and revalidation rows are neither column', () => {
  const header = [
    run('User Name', 20, 314),
    run('GEN', 100, 314),
    run('PRIV', 130, 314),
    run('Created By (Digital Signature Only)', 169, 314, 150),
    run('Disabled By (Digital Signature Only)', 380, 314, 150)
  ];
  const created = signatureFieldLabel(header, {x: 169, y: 292, width: 156, height: 14}),
    disabled = signatureFieldLabel(header, {x: 380, y: 292, width: 156, height: 14});
  assert.equal(created?.label, 'Created By (Digital Signature Only)');
  assert.match(created?.row ?? '', /^User Name GEN PRIV Created By .* Disabled By/);
  assert.equal(partIvSignatureColumn(created), 'created');
  assert.equal(partIvSignatureColumn(disabled), 'disabled');
  const modification = signatureFieldLabel(
    [
      run('Account Modification', 20, 171),
      run('SIGNATURE OF XYZ PROGRAM', 169, 171),
      run('(Access Added or Removed)', 20, 161),
      run('MANAGER (Or Delegate)', 169, 161)
    ],
    {x: 169, y: 139, width: 156, height: 14}
  );
  assert.equal(modification?.label, 'SIGNATURE OF XYZ PROGRAM MANAGER (Or Delegate)');
  assert.equal(laterChangeSignatureRow(modification), true);
  assert.equal(partIvSignatureColumn({label: 'Created By', row: 'Account Modification Created By'}), undefined);
  assert.equal(partIvSignatureColumn({label: 'Annual Revalidation By', row: 'Annual Revalidation By'}), undefined);
});

test('a field name decides first; only a name that says nothing falls back to its printed label', () => {
  assert.equal(suggestedSaarStage('Signature13'), undefined);
  assert.equal(
    suggestedSaarStage('Signature13', {label: "17. ORGANIZATION PM/GOV SPONSOR'S DIGITAL SIGNATURE"}),
    'supervisor',
    'the sponsor is checked before PM, so a PM/GOV sponsor label stays the supervisor'
  );
  assert.equal(
    suggestedSaarStage('Signature20', {label: '22. DIGITAL SIGNATURE OF XYZ PROGRAM MANAGER (Or Delegate)'}),
    'informationOwner'
  );
  assert.equal(suggestedSaarStage('Signature9', {label: '23. SIGNATURE OF XYZ ISSM/O'}), 'isso');
  assert.equal(suggestedSaarStage('Signature1', {label: "REQUESTOR'S DIGITAL SIGNATURE"}), 'requester');
  assert.equal(
    suggestedSaarStage('Supervisor Signature', {label: '23. SIGNATURE OF XYZ ISSM/O'}),
    'supervisor',
    'a name that says the stage is never overridden by the label'
  );
  assert.equal(suggestedSaarStage('XYZ PM Signature Mod 1', {label: 'Created By'}), undefined);
  assert.equal(
    suggestedSaarStage('Signature29', {
      label: 'SIGNATURE OF XYZ PROGRAM MANAGER (Or Delegate)',
      labelRow: 'Account Modification (Access Added or Removed) SIGNATURE OF XYZ PROGRAM MANAGER (Or Delegate)'
    }),
    undefined,
    'an account-modification row never signs a request'
  );
  assert.equal(suggestedSaarStage('Signature35', {label: 'Annual Revalidation By'}), undefined);
  assert.equal(suggestedSaarStage('Signature4', {label: 'Disabled By (Digital Signature Only)'}), undefined);
  assert.equal(suggestedSaarStage('XYZ Program Manager Signature'), 'informationOwner');
  const created = (name: string) => ({name, label: 'Created By (Digital Signature Only)'});
  assert.deepEqual(
    suggestSaarFieldMap([created('Signature2'), created('Signature3'), created('Signature6')]),
    {accountCreated: 'Signature2'},
    'of the Created By rows only the first (top) one is suggested'
  );
  assert.deepEqual(
    suggestSaarFieldMap([
      {name: 'Signature7', label: '23. SIGNATURE OF XYZ ISSM/O'},
      {name: 'Signature8', label: 'ISSO SIGNATURE'}
    ]),
    {},
    'two fields whose labels name the same approval leave it to the operator'
  );
});

type FieldSpec = {name: string; page: number; x: number; y: number; width: number};
/** A printed line, drawn as one run at 7 points unless `size` says otherwise. */
type LabelSpec = {text: string; page: number; x: number; y: number; size?: number};
type Layout = {
  pages: number;
  fields: FieldSpec[];
  labels: LabelSpec[];
  text?: {name: string; page: number; y: number}[];
};

const field = (name: string, page: number, x: number, y: number, width: number): FieldSpec => ({
  name,
  page,
  x,
  y,
  width
});
const label = (text: string, page: number, x: number, y: number): LabelSpec => ({text, page, x, y});

/**
 * The older DD 2875 layout: three pages, generic signature names, the label printed just above each box. Fields are
 * listed out of layout order on purpose, as a form's field order need not follow its pages.
 */
const oldLayout: Layout = {
  pages: 3,
  fields: [
    field('Signature2', 3, 169, 292, 156),
    field('Signature4', 3, 380, 292, 156),
    field('Signature3', 3, 169, 255, 156),
    field('Signature5', 3, 380, 255, 156),
    field('Signature6', 3, 169, 219, 156),
    field('Signature8', 3, 380, 219, 156),
    field('Signature27', 3, 169, 183, 156),
    field('Signature28', 3, 380, 183, 156),
    field('Signature9', 2, 102, 547, 150),
    field('Security Manager Digital Signature', 2, 352, 611, 230),
    field('XYZ PM Signature', 2, 295, 582, 288),
    field('Signature13', 1, 340, 77, 235),
    field('User Signature', 1, 171, 184, 289),
    field('Signature29', 3, 169, 139, 156),
    field('Signature30', 3, 380, 139, 156),
    field('Signature31', 3, 169, 85, 156),
    field('Signature32', 3, 380, 85, 156),
    field('Signature35', 3, 20, 39, 130),
    field('Signature36', 3, 160, 39, 130),
    field('Signature37', 3, 300, 39, 130),
    field('Signature38', 3, 440, 39, 130)
  ],
  labels: [
    label("REQUESTOR'S DIGITAL SIGNATURE", 1, 171, 195),
    label("17. ORGANIZATION PM/GOV SPONSOR'S DIGITAL SIGNATURE", 1, 340, 94),
    label('21. ORGANIZATION SECURITY MANAGER', 2, 352, 634),
    label('DIGITAL SIGNATURE', 2, 352, 624),
    label('22. DIGITAL SIGNATURE OF XYZ PROGRAM MANAGER (Or Delegate)', 2, 295, 598),
    label('23. SIGNATURE OF XYZ', 2, 102, 569),
    label('ISSM/O', 2, 102, 559),
    ...[314, 278, 242, 206].flatMap(y => [
      label('User Name', 3, 20, y),
      label('GEN', 3, 100, y),
      label('PRIV', 3, 130, y),
      label('Created By (Digital Signature Only)', 3, 169, y),
      label('Disabled By (Digital Signature Only)', 3, 380, y)
    ]),
    ...[
      [171, 161],
      [116, 106]
    ].flatMap(([upper = 0, lower = 0]) => [
      label('Account Modification', 3, 20, upper),
      label('SIGNATURE OF XYZ PROGRAM', 3, 169, upper),
      label('SIGNATURE OF XYZ', 3, 380, upper),
      label('(Access Added or Removed)', 3, 20, lower),
      label('MANAGER (Or Delegate)', 3, 169, lower),
      label('ISSM/O', 3, 380, lower)
    ]),
    ...[20, 160, 300, 440].map(x => label('Annual Revalidation By', 3, x, 62))
  ],
  text: [
    {name: '1 NAME Last First Middle Initial', page: 1, y: 700},
    {name: '2 ORGANIZATION', page: 1, y: 670},
    {name: '5 OFFICIAL EMAIL ADDRESS', page: 1, y: 640},
    {name: '20a SUPERVISORS EMAIL ADDRESS', page: 1, y: 140}
  ]
};

/** The current layout: four pages, and the field names already say each stage. */
const newLayout: Layout = {
  pages: 4,
  fields: [
    field('12 User Signature', 1, 171, 300, 289),
    field('14a Security Manager Digital Signature', 1, 171, 120, 289),
    field('20 ORGANIZATION PM/GOV SPONSOR DIGITAL SIGNATURE', 2, 300, 700, 260),
    field('21 XYZ PM Signature', 2, 300, 640, 260),
    field('22 XYZ ISSM/O DIGITAL SIGNATURE', 2, 300, 580, 260),
    ...[1, 2, 3, 4].flatMap(row => [
      field(`Part IV Row ${row} Created By Digital Signature`, 3, 169, 400 - row * 40, 156),
      field(`Part IV Row ${row} Disabled By Digital Signature`, 3, 380, 400 - row * 40, 156)
    ]),
    field('XYZ PM Signature Mod 1', 4, 169, 600, 156),
    field('XYZ ISSM/O Signature Mod 1', 4, 380, 600, 156),
    field('XYZ PM Signature Mod 2', 4, 169, 500, 156),
    field('XYZ ISSM/O Signature Mod 2', 4, 380, 500, 156)
  ],
  labels: [
    label('12. USER SIGNATURE', 1, 171, 316),
    label('14a. SECURITY MANAGER DIGITAL SIGNATURE', 1, 171, 136),
    label('20. ORGANIZATION PM/GOV SPONSOR DIGITAL SIGNATURE', 2, 300, 716)
  ],
  text: [
    {name: '4 OFFICIAL EMAIL ADDRESS', page: 1, y: 640},
    {name: '14 SECURITY MANAGER EMAIL', page: 1, y: 100},
    {name: '19 ORGANIZATION PM/GOV SPONSOR EMAIL', page: 2, y: 740},
    {name: 'RequesterSignatureGate', page: 1, y: 0}
  ]
};

/**
 * Builds a synthetic form in memory: labels drawn as page text, signature widgets at the given boxes, and some fields
 * signed (each with its signing date), the way the other SAAR signature tests simulate a signature.
 */
async function buildForm(
  layout: Layout,
  signed: Record<string, string> = {},
  values: Record<string, string> = {},
  /** Leave /P out of the signature widgets, and write each Rect from its top-right corner, as some producers do. */
  {omitPage = false, flipRect = false}: {omitPage?: boolean; flipRect?: boolean} = {}
): Promise<Uint8Array> {
  const pdf = await PDFDocument.create({updateMetadata: false}),
    font = await pdf.embedFont(StandardFonts.Helvetica),
    pages: PDFPage[] = Array.from({length: layout.pages}, () => pdf.addPage([612, 792])),
    form = pdf.getForm(),
    pageAt = (page: number) => {
      const found = pages[page - 1];
      if (!found) throw new Error(`The synthetic layout has no page ${page}.`);
      return found;
    };
  for (const item of layout.labels)
    pageAt(item.page).drawText(item.text, {x: item.x, y: item.y, size: item.size ?? 7, font});
  for (const item of layout.text ?? []) {
    const text = form.createTextField(item.name);
    if (values[item.name]) text.setText(values[item.name]);
    text.addToPage(pageAt(item.page), {x: 20, y: item.y, width: 120, height: item.y ? 14 : 0});
  }
  for (const item of layout.fields) {
    const page = pageAt(item.page),
      entry: Record<string, unknown> = {
        FT: 'Sig',
        T: PDFString.of(item.name),
        Type: 'Annot',
        Subtype: 'Widget',
        Rect: flipRect
          ? [item.x + item.width, item.y + 14, item.x, item.y]
          : [item.x, item.y, item.x + item.width, item.y + 14],
        ...(omitPage ? {} : {P: page.ref})
      },
      date = signed[item.name];
    if (date)
      entry.V = pdf.context.register(
        pdf.context.obj({
          Type: 'Sig',
          Filter: 'Adobe.PPKLite',
          ByteRange: [0, 100, 300, 50],
          Contents: PDFHexString.of('00ff'),
          M: PDFString.of(`D:${date.replaceAll('-', '')}120000Z`)
        })
      );
    // pdf-lib types a dictionary literal narrowly; this synthetic signature widget is a plain PDF dictionary.
    const ref = pdf.context.register(pdf.context.obj(entry as never));
    form.acroForm.addField(ref);
    page.node.addAnnot(ref);
  }
  return pdf.save({useObjectStreams: false});
}

const oldExpected = {
  requester: 'User Signature',
  supervisor: 'Signature13',
  securityManager: 'Security Manager Digital Signature',
  informationOwner: 'XYZ PM Signature',
  isso: 'Signature9',
  accountCreated: 'Signature2'
};
const newExpected = {
  requester: '12 User Signature',
  supervisor: '20 ORGANIZATION PM/GOV SPONSOR DIGITAL SIGNATURE',
  informationOwner: '21 XYZ PM Signature',
  isso: '22 XYZ ISSM/O DIGITAL SIGNATURE',
  securityManager: '14a Security Manager Digital Signature',
  accountCreated: 'Part IV Row 1 Created By Digital Signature'
};

test('setup suggests every stage on the older layout from printed labels, and nothing on later-change rows', async () => {
  const analysis = await analyzeSaarForm(await buildForm(oldLayout));
  assert.deepEqual(analysis.suggested, oldExpected);
  const byName = new Map(analysis.fields.map(item => [item.name, item]));
  assert.equal(
    saarFieldChoiceLabel(byName.get('Signature13') ?? {name: ''}),
    "Signature13 — page 1: ORGANIZATION PM/GOV SPONSOR'S DIGITAL SIGNATURE"
  );
  assert.equal(
    saarFieldChoiceLabel(byName.get('Signature9') ?? {name: ''}),
    'Signature9 — page 2: SIGNATURE OF XYZ ISSM/O'
  );
  assert.equal(
    saarFieldChoiceLabel(byName.get('Signature4') ?? {name: ''}),
    'Signature4 — page 3: Disabled By (Digital Signature Only)'
  );
  assert.match(byName.get('Signature29')?.labelRow ?? '', /^Account Modification/);
  assert.equal(saarFieldChoiceLabel({name: 'Signature1', page: 2}), 'Signature1 (page 2)');
  assert.deepEqual(
    analysis.fields.slice(0, 6).map(item => item.name),
    [
      'User Signature',
      'Signature13',
      'Security Manager Digital Signature',
      'XYZ PM Signature',
      'Signature9',
      'Signature2'
    ],
    'fields come in layout order, page by page and top to bottom, whatever order the form lists them in'
  );
  assert.deepEqual(
    saarStageOrder(
      analysis.suggested,
      analysis.fields.map(item => item.name)
    ),
    ['requester', 'supervisor', 'securityManager', 'informationOwner', 'isso', 'accountCreated']
  );
});

test('the current layout keeps its name-based suggestions and signing order', async () => {
  const analysis = await analyzeSaarForm(await buildForm(newLayout));
  assert.deepEqual(analysis.suggested, newExpected);
  assert.deepEqual(
    saarStageOrder(
      analysis.suggested,
      analysis.fields.map(item => item.name)
    ),
    ['requester', 'securityManager', 'supervisor', 'informationOwner', 'isso', 'accountCreated']
  );
  assert.equal(
    (await readSaarSignatureFields(await buildForm(newLayout))).some(item => item.label !== undefined),
    false,
    'labels are read only when asked for'
  );
});

test('with both layouts stored, each copy matches its own template and follows its own signing order', async () => {
  const oldBlank = await buildForm(oldLayout),
    newBlank = await buildForm(newLayout),
    templates: SaarTemplateSet = {
      templates: [
        saarTemplate(oldExpected, {
          id: 'blank',
          fields: (await readSaarSignatureFields(oldBlank)).map(item => item.name)
        }),
        saarTemplate(newExpected, {
          id: 'rev2',
          filename: 'DD2875_rev2.pdf',
          fields: (await readSaarSignatureFields(newBlank)).map(item => item.name)
        }) satisfies SaarTemplate
      ],
      defaultId: 'rev2'
    };
  const old = await readSaarCopyForm(
    await buildForm(oldLayout, {'User Signature': '2026-11-02', Signature13: '2026-11-03'}),
    templates
  );
  assert.equal(old.template.id, 'blank');
  assert.equal(nextSaarStage(old.map, old.copy.signedFieldNames, old.copy.formFieldOrder), 'securityManager');
  const fresh = await readSaarCopyForm(
    await buildForm(newLayout, {
      '12 User Signature': '2026-11-02',
      '14a Security Manager Digital Signature': '2026-11-03'
    }),
    templates
  );
  assert.equal(fresh.template.id, 'rev2');
  assert.equal(nextSaarStage(fresh.map, fresh.copy.signedFieldNames, fresh.copy.formFieldOrder), 'supervisor');
});

test('Sync reads Part IV Created By and Disabled By on the older layout from the printed column', async () => {
  const read = async (signed: Record<string, string>) => {
    const fields = await readSaarFormFields(await buildForm(oldLayout, signed));
    return {fields, base: saarReadBase(fields, 'jane.doe@example.test', 'SAAR AcroForm', 'synthetic.pdf', false)};
  };
  const created = await read({'User Signature': '2026-10-01', Signature2: '2026-11-20'});
  assert.equal(created.fields.createdBySigned, true);
  assert.equal(created.fields.disabledBySigned, false);
  assert.equal(created.fields.createdDate, '2026-11-20');
  assert.equal(created.fields.requestDate, '2026-10-01');
  // saarAccountDate (evidence-storage) and the filename check in page.tsx read exactly these fields.
  assert.deepEqual([created.base.createdBySigned, created.base.createdDate], [true, '2026-11-20']);
  const disabled = await read({Signature2: '2026-11-20', Signature4: '2026-12-05'});
  assert.equal(disabled.fields.disabledBySigned, true);
  assert.equal(disabled.fields.disabledDate, '2026-12-05');
  assert.equal(disabled.base.disabledBySigned, true, 'so the filename check allows a disabled SAAR');
  const laterRows = await read({Signature29: '2026-12-01', Signature30: '2026-12-01', Signature35: '2026-12-02'});
  assert.equal(laterRows.fields.createdBySigned, false, 'a modification or revalidation row is not Part IV');
  assert.equal(laterRows.fields.disabledBySigned, false);
  const approvals = await read({Signature13: '2026-10-02', Signature9: '2026-10-03'});
  assert.equal(approvals.fields.createdBySigned, false);
  assert.equal(approvals.fields.disabledBySigned, false);
});

test('Sync on the current layout still reads Part IV from the field names', async () => {
  const fields = await readSaarFormFields(
    await buildForm(newLayout, {
      'Part IV Row 1 Created By Digital Signature': '2026-11-20',
      'Part IV Row 1 Disabled By Digital Signature': '2026-12-05'
    })
  );
  assert.equal(fields.createdBySigned, true);
  assert.equal(fields.disabledBySigned, true);
  assert.equal(fields.disabledDate, '2026-12-05');
});

test('approver emails are skipped whatever their block number, and the request date follows any user block', async () => {
  const old = await readSaarFormFields(
    await buildForm(oldLayout, {}, {'20a SUPERVISORS EMAIL ADDRESS': 'boss@example.test'})
  );
  assert.equal(old.email, undefined, "the supervisor's email is never the requester's");
  const oldWithOfficial = await readSaarFormFields(
    await buildForm(
      oldLayout,
      {},
      {'5 OFFICIAL EMAIL ADDRESS': 'jane.doe@example.test', '20a SUPERVISORS EMAIL ADDRESS': 'boss@example.test'}
    )
  );
  assert.equal(oldWithOfficial.email, 'jane.doe@example.test');
  // No-regression check: the current layout's approver email fields were already skipped before this change.
  const current = await readSaarFormFields(
    await buildForm(
      newLayout,
      {},
      {'14 SECURITY MANAGER EMAIL': 'secmgr@example.test', '19 ORGANIZATION PM/GOV SPONSOR EMAIL': 'pm@example.test'}
    )
  );
  assert.equal(current.email, undefined);
  const renumbered = await readSaarFormFields(
    await buildForm(
      {...newLayout, fields: [field('13 User Signature', 1, 171, 300, 289)]},
      {
        '13 User Signature': '2026-09-15'
      }
    )
  );
  assert.equal(renumbered.requestDate, '2026-09-15');
});

test('in page text, an email after a plural approver heading is not the official email', () => {
  assert.equal(
    officialEmailFromText('5. OFFICIAL EMAIL ADDRESS 20a. SUPERVISORS EMAIL ADDRESS boss@example.test'),
    undefined
  );
  assert.equal(officialEmailFromText('5. OFFICIAL EMAIL ADDRESS 19. SPONSORS E-MAIL boss@example.test'), undefined);
  assert.equal(
    officialEmailFromText(
      '5. OFFICIAL EMAIL ADDRESS jane.doe@example.test 20a. SUPERVISORS EMAIL ADDRESS boss@example.test'
    ),
    'jane.doe@example.test'
  );
});

test('a requester date field with any block number is the request date; an approver date never is', async () => {
  const dates: Layout = {
    pages: 1,
    fields: [field('Signature1', 1, 171, 300, 289)],
    labels: [],
    text: [
      {name: '17 SUPERVISOR DATE', page: 1, y: 640},
      {name: '13 USER SIGNATURE DATE', page: 1, y: 600}
    ]
  };
  const both = await readSaarFormFields(
    await buildForm(dates, {}, {'17 SUPERVISOR DATE': '10/01/2026', '13 USER SIGNATURE DATE': '09/15/2026'})
  );
  assert.equal(both.requestDate, '2026-09-15');
  const approverOnly = await readSaarFormFields(await buildForm(dates, {}, {'17 SUPERVISOR DATE': '10/01/2026'}));
  assert.equal(approverOnly.requestDate, undefined);
});

test('a Part IV row read as one run says neither column, so a Created By signature is never "disabled"', () => {
  const merged = [
      run('User Name GEN PRIV Created By (Digital Signature Only) Disabled By (Digital Signature Only)', 20, 314, 520)
    ],
    created = signatureFieldLabel(merged, {x: 169, y: 292, width: 156, height: 14}),
    disabled = signatureFieldLabel(merged, {x: 380, y: 292, width: 156, height: 14});
  assert.equal(created, undefined, 'a run that spans the whole row is not the label of one box');
  assert.equal(disabled, undefined);
  const both = {label: 'Created By (Digital Signature Only) Disabled By (Digital Signature Only)', row: ''};
  assert.equal(partIvSignatureColumn(both), undefined);
  assert.equal(suggestedSaarStage('Signature2', {label: both.label}), undefined);
});

test('a heading between the label lines still marks an account-modification row', () => {
  const printed = signatureFieldLabel(
    [
      run('SIGNATURE OF XYZ PROGRAM', 169, 171),
      run('Account Modification (Access Added or Removed)', 20, 166, 140),
      run('MANAGER (Or Delegate)', 169, 161)
    ],
    {x: 169, y: 139, width: 156, height: 14}
  );
  assert.equal(printed?.label, 'SIGNATURE OF XYZ PROGRAM MANAGER (Or Delegate)');
  assert.equal(laterChangeSignatureRow(printed), true);
  assert.equal(suggestedSaarStage('Signature29', {label: printed?.label, labelRow: printed?.row}), undefined);
});

test('a tall box finds the label printed above its top', () => {
  assert.equal(
    signatureFieldLabel([run('SIGNATURE OF XYZ ISSM/O', 102, 610)], {x: 102, y: 547, width: 150, height: 48})?.label,
    'SIGNATURE OF XYZ ISSM/O'
  );
});

test('on the older layout with each Part IV row drawn as one run, no Part IV column is guessed', async () => {
  const merged: Layout = {
    ...oldLayout,
    labels: oldLayout.labels
      .filter(item => !(item.page === 3 && [314, 278, 242, 206].includes(item.y)))
      .concat(
        [314, 278, 242, 206].map(y => ({
          // pdf.js returns a line drawn with single spaces as one item; at 10 points it reaches over both columns.
          text: 'User Name GEN PRIV Created By (Digital Signature Only) Disabled By (Digital Signature Only)',
          page: 3,
          x: 20,
          y,
          size: 10
        }))
      )
  };
  const {accountCreated, ...rest} = oldExpected;
  assert.equal(accountCreated, 'Signature2');
  assert.deepEqual(
    (await analyzeSaarForm(await buildForm(merged))).suggested,
    rest,
    'every other stage is still suggested; Part IV is left to the operator'
  );
  const fields = await readSaarFormFields(await buildForm(merged, {Signature2: '2026-11-20'}));
  assert.equal(fields.disabledBySigned, false, 'a Created By signature is never reported as a disabled account');
  assert.equal(fields.disabledDate, undefined);
});

test('on the older layout with the modification heading between its label lines, the real ISSO is still suggested', async () => {
  const heading: Layout = {
    ...oldLayout,
    labels: oldLayout.labels
      .filter(item => item.text !== 'Account Modification' && item.text !== '(Access Added or Removed)')
      .concat([166, 111].map(y => label('Account Modification (Access Added or Removed)', 3, 20, y)))
  };
  assert.deepEqual((await analyzeSaarForm(await buildForm(heading))).suggested, oldExpected);
  const fields = await readSaarFormFields(
    await buildForm(heading, {Signature29: '2026-12-01', Signature30: '2026-12-01'})
  );
  assert.equal(fields.createdBySigned, false);
  assert.equal(fields.disabledBySigned, false);
});

test('widgets without /P, and with Rect written from the top-right corner, are still placed and labelled', async () => {
  const options = {omitPage: true, flipRect: true},
    analysis = await analyzeSaarForm(await buildForm(oldLayout, {}, {}, options));
  assert.deepEqual(analysis.suggested, oldExpected);
  assert.equal(analysis.fields.find(item => item.name === 'Signature13')?.page, 1);
  const fields = await readSaarFormFields(await buildForm(oldLayout, {Signature2: '2026-11-20'}, {}, options));
  assert.equal(fields.createdBySigned, true);
  assert.equal(fields.createdDate, '2026-11-20');
});

test('a stored template whose form lists its fields out of page order signs in layout order', async () => {
  // The form lists the sponsor before the Security Manager, who signs on page 1.
  const shuffled: Layout = {
      ...newLayout,
      fields: [...newLayout.fields.slice(2, 3), ...newLayout.fields.slice(0, 2), ...newLayout.fields.slice(3)]
    },
    blank = await buildForm(shuffled),
    names = (await readSaarSignatureFields(blank)).map(item => item.name);
  assert.deepEqual(names.slice(0, 3), [
    '12 User Signature',
    '14a Security Manager Digital Signature',
    '20 ORGANIZATION PM/GOV SPONSOR DIGITAL SIGNATURE'
  ]);
  const templates: SaarTemplateSet = {
      templates: [saarTemplate(newExpected, {id: 'rev2', fields: names})],
      defaultId: 'rev2'
    },
    copy = await readSaarCopyForm(await buildForm(shuffled, {'12 User Signature': '2026-11-02'}), templates);
  assert.equal(nextSaarStage(copy.map, copy.copy.signedFieldNames, copy.copy.formFieldOrder), 'securityManager');
});
