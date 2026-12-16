import test from 'node:test';
import assert from 'node:assert/strict';
import {PDFDict, PDFDocument, PDFName, PDFString} from 'pdf-lib';
import {
  firstEmailFromText,
  officialEmailFromText,
  parseSaarName,
  parseSaarRequestDate,
  readSaarFormFields
} from '../app/saar-form-utils.ts';
import {sanitizedXfaCases} from './fixtures/saar/compatibility-cases.ts';
import {elementAt} from './support/defined.ts';

test('supports every sanitized DD2875 compatibility-corpus packet', async () => {
  for (const item of sanitizedXfaCases) {
    const pdf = await PDFDocument.create();
    pdf.addPage([612, 792]);
    const datasets = pdf.context.register(pdf.context.flateStream(item.xml)),
      xfa = pdf.context.obj([PDFString.of('datasets'), datasets]),
      acro = pdf.context.obj({Fields: [], XFA: xfa});
    pdf.catalog.set(PDFName.of('AcroForm'), pdf.context.register(acro));
    const result = await readSaarFormFields(await pdf.save({useObjectStreams: false}));
    assert.equal(result.identity?.last, item.expected.last, item.name);
    assert.equal(result.identity?.first, item.expected.first, item.name);
    assert.equal(result.identity?.middle, item.expected.middle, item.name);
    assert.equal(result.organization, item.expected.organization, item.name);
    assert.equal(result.email, item.expected.email, item.name);
    assert.equal(result.designation, item.expected.designation, item.name);
  }
});

test('reads name, organization, and official email from the derived SAAR AcroForm', async () => {
  const pdf = await PDFDocument.create(),
    page = pdf.addPage([612, 792]),
    form = pdf.getForm();
  for (const [name, value, y] of [
    ['1 NAME Last First Middle Initial', 'Brown, Jacob A', 700],
    ['2 ORGANIZATION', 'LM', 650],
    ['4 OFFICIAL EMAIL ADDRESS', 'jacob.brown@example.mil', 600]
  ] as const) {
    const field = form.createTextField(name);
    field.setText(value);
    field.addToPage(page, {x: 20, y, width: 300, height: 20});
  }
  const result = await readSaarFormFields(await pdf.save());
  assert.deepEqual(result, {
    fillable: true,
    format: 'AcroForm',
    identity: {last: 'Brown', first: 'Jacob', middle: 'A'},
    organization: 'LM',
    email: 'jacob.brown@example.mil',
    signedFieldNames: [],
    createdBySigned: false,
    disabledBySigned: false
  });
});

test('accepts a simplified Official Email AcroForm field name', async () => {
  const pdf = await PDFDocument.create(),
    page = pdf.addPage([612, 792]),
    form = pdf.getForm(),
    field = form.createTextField('Official Email');
  field.setText('alternate.user@example.com');
  field.addToPage(page, {x: 20, y: 600, width: 300, height: 20});
  const result = await readSaarFormFields(await pdf.save());
  assert.equal(result.email, 'alternate.user@example.com');
});

test('reads the selected Designation of Person checkbox from a derived SAAR AcroForm', async () => {
  const pdf = await PDFDocument.create(),
    page = pdf.addPage([612, 792]),
    form = pdf.getForm();
  for (const [name, checked, x] of [
    ['MILITARY', false, 20],
    ['CIVILIAN', false, 120],
    ['CONTRACTOR', true, 220]
  ] as const) {
    const field = form.createCheckBox(name);
    field.addToPage(page, {x, y: 550, width: 16, height: 16});
    if (checked) field.check();
  }
  const result = await readSaarFormFields(await pdf.save());
  assert.equal(result.designation, 'CTR');
});

test('reads the selected Designation of Person checkbox from DD2875 XFA data', async () => {
  const pdf = await PDFDocument.create();
  pdf.addPage([612, 792]);
  const xml =
      '<?xml version="1.0"?><xfa:datasets xmlns:xfa="http://www.xfa.org/schema/xfa-data/1.0/"><xfa:data><form1><page1><Part1><mil9>1</mil9><civ9>0</civ9><ctr9>0</ctr9></Part1></page1></form1></xfa:data></xfa:datasets>',
    datasets = pdf.context.register(pdf.context.flateStream(xml)),
    xfa = pdf.context.obj([PDFString.of('datasets'), datasets]),
    acro = pdf.context.obj({Fields: [], XFA: xfa});
  pdf.catalog.set(PDFName.of('AcroForm'), pdf.context.register(acro));
  const result = await readSaarFormFields(await pdf.save({useObjectStreams: false}));
  assert.equal(result.designation, 'MIL');
});

test('does not classify an ambiguous SAAR with multiple Designation of Person boxes selected', async () => {
  const pdf = await PDFDocument.create(),
    page = pdf.addPage([612, 792]),
    form = pdf.getForm();
  for (const [name, x] of [
    ['MILITARY', 20],
    ['CIVILIAN', 120]
  ] as const) {
    const field = form.createCheckBox(name);
    field.addToPage(page, {x, y: 550, width: 16, height: 16});
    field.check();
  }
  const result = await readSaarFormFields(await pdf.save());
  assert.equal(result.designation, undefined);
});

test('prioritizes OFFICIAL/ORGANIZATION E-MAIL ADDRESS over other email fields', async () => {
  const pdf = await PDFDocument.create(),
    page = pdf.addPage([612, 792]),
    form = pdf.getForm(),
    sponsor = form.createTextField('Sponsor E-mail');
  sponsor.setText('sponsor@example.mil');
  sponsor.addToPage(page, {x: 20, y: 500, width: 300, height: 20});
  const official = form.createTextField('4. OFFICIAL/ORGANIZATION E-MAIL ADDRESS');
  official.setText('user.official@example.mil');
  official.addToPage(page, {x: 20, y: 650, width: 300, height: 20});
  const result = await readSaarFormFields(await pdf.save());
  assert.equal(result.email, 'user.official@example.mil');
});

test('recovers the visible Official Email value stored on the field widget', async () => {
  const pdf = await PDFDocument.create(),
    page = pdf.addPage([612, 792]),
    form = pdf.getForm(),
    field = form.createTextField('4. OFFICIAL/ORGANIZATION E-MAIL ADDRESS');
  field.addToPage(page, {x: 20, y: 650, width: 300, height: 20});
  elementAt(field.acroField.getWidgets(), 0).dict.set(PDFName.of('V'), PDFString.of('widget.user@example.mil'));
  const result = await readSaarFormFields(await pdf.save({useObjectStreams: false}));
  assert.equal(result.email, 'widget.user@example.mil');
});

test('recovers the visible Official Email value from a widget appearance when the canonical value is absent', async () => {
  const pdf = await PDFDocument.create(),
    page = pdf.addPage([612, 792]),
    form = pdf.getForm(),
    field = form.createTextField('4. OFFICIAL/ORGANIZATION E-MAIL ADDRESS');
  field.setText('appearance.user@example.mil');
  field.addToPage(page, {x: 20, y: 650, width: 300, height: 20});
  form.updateFieldAppearances();
  field.acroField.dict.delete(PDFName.of('V'));
  const result = await readSaarFormFields(await pdf.save({useObjectStreams: false}));
  assert.equal(result.email, 'appearance.user@example.mil');
});

test('recovers Official Email from the default widget value', async () => {
  const pdf = await PDFDocument.create(),
    page = pdf.addPage([612, 792]),
    form = pdf.getForm(),
    field = form.createTextField('4. OFFICIAL/ORGANIZATION E-MAIL ADDRESS');
  field.addToPage(page, {x: 20, y: 650, width: 300, height: 20});
  field.acroField.dict.set(PDFName.of('DV'), PDFString.of('default.user@example.mil'));
  const result = await readSaarFormFields(await pdf.save({useObjectStreams: false}));
  assert.equal(result.email, 'default.user@example.mil');
});

test('uses widget page position to choose the first user email from the top of the form', async () => {
  const pdf = await PDFDocument.create(),
    page = pdf.addPage([612, 792]),
    form = pdf.getForm(),
    lower = form.createTextField('Additional Contact');
  lower.setText('lower@example.mil');
  lower.addToPage(page, {x: 20, y: 300, width: 300, height: 20});
  const upper = form.createTextField('User Contact');
  upper.setText('upper@example.mil');
  upper.addToPage(page, {x: 20, y: 650, width: 300, height: 20});
  const result = await readSaarFormFields(await pdf.save());
  assert.equal(result.email, 'upper@example.mil');
});

test('reads equivalent fields from an official DD2875-style XFA datasets packet', async () => {
  const pdf = await PDFDocument.create();
  pdf.addPage([612, 792]);
  const xml =
    '<?xml version="1.0"?><xfa:datasets xmlns:xfa="http://www.xfa.org/schema/xfa-data/1.0/"><xfa:data><form1><page1><Part1><Organization2>Boeing</Organization2><Email_Address5>vivian.shaw@example.mil</Email_Address5><signedDate12>08/26/2026</signedDate12></Part1></page1><name1>Shaw, Vivian R</name1></form1></xfa:data></xfa:datasets>';
  const datasets = pdf.context.register(pdf.context.flateStream(xml)),
    xfa = pdf.context.obj([PDFString.of('datasets'), datasets]),
    acro = pdf.context.obj({Fields: [], XFA: xfa});
  pdf.catalog.set(PDFName.of('AcroForm'), pdf.context.register(acro));
  const result = await readSaarFormFields(await pdf.save({useObjectStreams: false}));
  assert.deepEqual(result, {
    fillable: true,
    format: 'XFA',
    identity: {last: 'Shaw', first: 'Vivian', middle: 'R'},
    organization: 'Boeing',
    email: 'vivian.shaw@example.mil',
    requestDate: '2026-08-26',
    createdBySigned: false,
    disabledBySigned: false,
    signedFieldNames: []
  });
});

test('uses populated AcroForm data when an XFA datasets packet is stale and blank', async () => {
  const base = await PDFDocument.create(),
    page = base.addPage([612, 792]),
    form = base.getForm(),
    official = form.createTextField('4. OFFICIAL/ORGANIZATION E-MAIL ADDRESS');
  official.setText('merged.user@example.mil');
  official.addToPage(page, {x: 20, y: 650, width: 300, height: 20});
  const pdf = await PDFDocument.load(await base.save({useObjectStreams: false})),
    xml =
      '<?xml version="1.0"?><xfa:datasets xmlns:xfa="http://www.xfa.org/schema/xfa-data/1.0/"><xfa:data><form1><Email_Address5 /></form1></xfa:data></xfa:datasets>',
    datasets = pdf.context.register(pdf.context.flateStream(xml)),
    acro = pdf.catalog.lookup(PDFName.of('AcroForm'));
  assert.ok(acro instanceof PDFDict);
  acro.set(PDFName.of('XFA'), pdf.context.obj([PDFString.of('datasets'), datasets]));
  const result = await readSaarFormFields(await pdf.save({useObjectStreams: false}));
  assert.equal(result.format, 'XFA');
  assert.equal(result.email, 'merged.user@example.mil');
});

test('does not substitute a sponsor field when the official AcroForm email is blank', async () => {
  const pdf = await PDFDocument.create(),
    page = pdf.addPage([612, 792]),
    form = pdf.getForm(),
    official = form.createTextField('4. OFFICIAL/ORGANIZATION E-MAIL ADDRESS');
  official.addToPage(page, {x: 20, y: 650, width: 300, height: 20});
  const sponsor = form.createTextField('Sponsor E-mail');
  sponsor.setText('sponsor@example.mil');
  sponsor.addToPage(page, {x: 20, y: 500, width: 300, height: 20});
  const result = await readSaarFormFields(await pdf.save());
  assert.equal(result.email, undefined);
});

test('an XFA SAAR’s approver email widgets never stand in for a blank requester email', async () => {
  const xfaSaar = async (requester: string) => {
    const base = await PDFDocument.create(),
      page = base.addPage([612, 792]),
      form = base.getForm();
    const own = form.createTextField('Email_Address5');
    if (requester) own.setText(requester);
    own.addToPage(page, {x: 20, y: 650, width: 300, height: 20});
    const supervisor = form.createTextField('Email14');
    supervisor.setText('supervisor@example.test');
    supervisor.addToPage(page, {x: 20, y: 400, width: 300, height: 20});
    const security = form.createTextField('form1[0].#subform[0].Email17[0]');
    security.setText('security@example.test');
    security.addToPage(page, {x: 20, y: 300, width: 300, height: 20});
    const pdf = await PDFDocument.load(await base.save({useObjectStreams: false})),
      acro = pdf.catalog.lookup(PDFName.of('AcroForm'));
    assert.ok(acro instanceof PDFDict);
    const xml =
      '<?xml version="1.0"?><xfa:datasets xmlns:xfa="http://www.xfa.org/schema/xfa-data/1.0/"><xfa:data><form1><name1>Shaw, Vivian</name1><Email_Address5/><Email14>supervisor@example.test</Email14><Email17>security@example.test</Email17></form1></xfa:data></xfa:datasets>';
    acro.set(
      PDFName.of('XFA'),
      pdf.context.obj([PDFString.of('datasets'), pdf.context.register(pdf.context.flateStream(xml))])
    );
    return readSaarFormFields(await pdf.save({useObjectStreams: false}));
  };
  assert.equal(
    (await xfaSaar('')).email,
    undefined,
    'the supervisor and security manager fields are not the requester'
  );
  assert.equal(
    (await xfaSaar('vivian.shaw@example.test')).email,
    'vivian.shaw@example.test',
    'a filled requester field is still read'
  );
});

test('reads the official email from UTF-16 XFA datasets', async () => {
  const pdf = await PDFDocument.create();
  pdf.addPage([612, 792]);
  const xml =
      '<?xml version="1.0" encoding="UTF-16"?><xfa:datasets xmlns:xfa="http://www.xfa.org/schema/xfa-data/1.0/"><xfa:data><form1><name1>Shaw, Vivian</name1><Organization2>LM</Organization2><Email_Address5>vivian.shaw@example.mil</Email_Address5></form1></xfa:data></xfa:datasets>',
    bytes = new Uint8Array(2 + xml.length * 2);
  bytes[0] = 0xff;
  bytes[1] = 0xfe;
  for (let index = 0; index < xml.length; index++) {
    const value = xml.charCodeAt(index);
    bytes[2 + index * 2] = value & 0xff;
    bytes[3 + index * 2] = value >> 8;
  }
  const datasets = pdf.context.register(pdf.context.flateStream(bytes)),
    xfa = pdf.context.obj([PDFString.of('datasets'), datasets]),
    acro = pdf.context.obj({Fields: [], XFA: xfa});
  pdf.catalog.set(PDFName.of('AcroForm'), pdf.context.register(acro));
  const result = await readSaarFormFields(await pdf.save({useObjectStreams: false}));
  assert.equal(result.email, 'vivian.shaw@example.mil');
});

test('uses the first non-official email-valued XFA field before later supervisor fields', async () => {
  const pdf = await PDFDocument.create();
  pdf.addPage([612, 792]);
  const xml =
    '<?xml version="1.0"?><xfa:datasets xmlns:xfa="http://www.xfa.org/schema/xfa-data/1.0/"><xfa:data><form1><UserContact>jacob.brown@example.mil</UserContact><SupervisorEmail>supervisor@example.mil</SupervisorEmail></form1></xfa:data></xfa:datasets>';
  const datasets = pdf.context.register(pdf.context.flateStream(xml)),
    xfa = pdf.context.obj([PDFString.of('datasets'), datasets]),
    acro = pdf.context.obj({Fields: [], XFA: xfa});
  pdf.catalog.set(PDFName.of('AcroForm'), pdf.context.register(acro));
  const result = await readSaarFormFields(await pdf.save({useObjectStreams: false}));
  assert.equal(result.email, 'jacob.brown@example.mil');
});

test('reads Part IV XFA processing and disabling account-action dates', async () => {
  const pdf = await PDFDocument.create();
  pdf.addPage([612, 792]);
  const xml =
    '<?xml version="1.0"?><xfa:datasets xmlns:xfa="http://www.xfa.org/schema/xfa-data/1.0/"><xfa:data><form1><name1>Brown, Jacob</name1><Organization2>LM</Organization2><NameProcessed>Administrator</NameProcessed><ProcessedsignedDate>08/26/2026</ProcessedsignedDate><NameDisabled>Administrator</NameDisabled><DisabledsignedDate>09/01/2026</DisabledsignedDate></form1></xfa:data></xfa:datasets>';
  const datasets = pdf.context.register(pdf.context.flateStream(xml)),
    xfa = pdf.context.obj([PDFString.of('datasets'), datasets]),
    acro = pdf.context.obj({Fields: [], XFA: xfa});
  pdf.catalog.set(PDFName.of('AcroForm'), pdf.context.register(acro));
  const result = await readSaarFormFields(await pdf.save({useObjectStreams: false}));
  assert.equal(result.createdBySigned, true);
  assert.equal(result.createdDate, '2026-08-26');
  assert.equal(result.disabledBySigned, true);
  assert.equal(result.disabledDate, '2026-09-01');
});

test('parses supported requester signature dates and rejects impossible dates', () => {
  assert.equal(parseSaarRequestDate("D:20260826153000-06'00'"), '2026-08-26');
  assert.equal(parseSaarRequestDate('26AUG2026'), '2026-08-26');
  assert.equal(parseSaarRequestDate('AUG 26 2026'), '2026-08-26');
  assert.equal(parseSaarRequestDate('02/31/2026'), undefined);
});

test('rejects a PDF without AcroForm or XFA form data', async () => {
  const pdf = await PDFDocument.create();
  pdf.addPage([612, 792]);
  assert.deepEqual(await readSaarFormFields(await pdf.save()), {fillable: false});
});

test('parses Last, First, Middle and rejects template names', () => {
  assert.deepEqual(parseSaarName('De Camp, Adam J'), {last: 'De Camp', first: 'Adam', middle: 'J'});
  assert.deepEqual(parseSaarName('Brown Jacob Q'), {last: 'Brown', first: 'Jacob', middle: 'Q'});
  assert.equal(parseSaarName('Last, First M'), undefined);
});

test('finds a valid email immediately after the Official Email label', () => {
  assert.equal(
    officialEmailFromText('4. OFFICIAL EMAIL ADDRESS Jacob.Brown@Example.mil 5. JOB TITLE'),
    'jacob.brown@example.mil'
  );
  assert.equal(officialEmailFromText('Official E-mail: vivian.shaw@example.com'), 'vivian.shaw@example.com');
  assert.equal(
    officialEmailFromText('4. OFFICIAL/ORGANIZATION E\u00adMAIL ADDRESS user.name@example.mil 5. JOB TITLE'),
    'user.name@example.mil'
  );
  assert.equal(
    officialEmailFromText('4. OFFICIAL/ORGANIZATION E-MAIL ADDRESS user.name @ example . mil 5. JOB TITLE'),
    'user.name@example.mil'
  );
  assert.equal(officialEmailFromText('Email jacob@example.mil without the required label'), undefined);
});

test('uses the first email in selectable top-to-bottom text as the final fallback', () => {
  assert.equal(
    firstEmailFromText('NAME Brown, Jacob user.official@example.mil SUPERVISOR sponsor@example.mil'),
    'user.official@example.mil'
  );
});

test("does not substitute another official's email for the user email", () => {
  assert.equal(officialEmailFromText('OFFICIAL EMAIL ADDRESS Supervisor Email supervisor@example.mil'), undefined);
  assert.equal(officialEmailFromText('OFFICIAL EMAIL ADDRESS invalid-address PHONE 555-0100'), undefined);
});
