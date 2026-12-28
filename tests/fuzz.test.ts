import test from 'node:test';
import assert from 'node:assert/strict';
import {verifyAuditText} from '../app/audit-utils.ts';
import {classifyEvidenceCollision} from '../app/cleanup-utils.ts';
import {
  normalizeFilenameOrganization,
  organizationFromFolderPath,
  validOrganizationFolderName
} from '../app/document-renamer-utils.ts';
import {inspectEvidenceBytes} from '../app/evidence-validation.ts';
import {
  artifactKinds,
  canonicalEvidenceFilename,
  disabledSaarFilename,
  evidenceFilenamePassesStorageGate,
  fileTokenList,
  fileTokens,
  filenameIdentityMatches,
  filenameMatchesKind,
  identityFromFilename,
  personFromIncompleteFilename,
  legacy8570MemoFilename,
  looksLikeEvidenceFilename,
  normalizeFilenameDate,
  organizationArtifactStorageFolder,
  organizationFrom,
  parseDate,
  preserveEvidenceExtension,
  validateNewUserSaarFilename,
  zipFilenameNeedsRework
} from '../app/filename-utils.ts';
import {officialEmailFromText, readSaarFormFields} from '../app/saar-form-utils.ts';
import {saarEmailAdmission} from '../app/saar-ingest-utils.ts';
import {readSyncIndex} from '../app/sync-utils.ts';
import {
  activeUserProtectsEvidenceFromDeletion,
  archiveRetentionDisposition,
  hasActiveDuplicateEvidenceScope,
  type DeletionEvidenceUser
} from '../app/workflow-utils.ts';
import {PDFDocument, PDFName, PDFString} from 'pdf-lib';
import {elementAt} from './support/defined.ts';

const configuredSeed = Number(process.env.ISUT_FUZZ_SEED ?? 0x53a91f27);
let seed = (Number.isSafeInteger(configuredSeed) && configuredSeed !== 0 ? configuredSeed : 0x53a91f27) >>> 0;
function random() {
  seed ^= seed << 13;
  seed ^= seed >>> 17;
  seed ^= seed << 5;
  return (seed >>> 0) / 0x100000000;
}
function pick<T>(values: readonly T[]) {
  // random() is in [0, 1), so the index is always inside a non-empty list.
  return elementAt(values, Math.floor(random() * values.length));
}
function randomCase(value: string) {
  return Array.from(value, character =>
    /[A-Za-z]/.test(character) ? (random() < 0.5 ? character.toLowerCase() : character.toUpperCase()) : character
  ).join('');
}
const fuzzCharacters = [
  'A',
  'z',
  '0',
  '_',
  '-',
  ',',
  ' ',
  '(',
  ')',
  '.',
  '/',
  '\\',
  '\0',
  '\n',
  '\r',
  '\t',
  'é',
  '中',
  '😀',
  '%',
  '?',
  '*',
  String.fromCharCode(0x7f)
];
function randomText(maxLength = 700) {
  const length = Math.floor(random() * maxLength);
  let value = '';
  for (let index = 0; index < length; index++) value += pick(fuzzCharacters);
  return value;
}
const monthNames = ['JAN', 'FEB', 'MAR', 'APR', 'MAY', 'JUN', 'JUL', 'AUG', 'SEP', 'OCT', 'NOV', 'DEC'];
function dateToken(value: Date) {
  return `${String(value.getUTCDate()).padStart(2, '0')}${monthNames[value.getUTCMonth()]}${value.getUTCFullYear()}`;
}
function expectedArchiveBucket(date: Date, asOf: Date) {
  const supersededBefore = new Date(asOf);
  supersededBefore.setUTCHours(0, 0, 0, 0);
  supersededBefore.setUTCFullYear(supersededBefore.getUTCFullYear() - 5);
  return date < supersededBefore ? 'Superseded' : 'Archive';
}

test('fuzzes filename parsing without uncaught parser failures', () => {
  for (let index = 0; index < 5000; index++) {
    const filename = randomText();
    assert.doesNotThrow(() => {
      fileTokenList(filename);
      fileTokens(filename);
      parseDate(filename);
      normalizeFilenameDate(filename);
      organizationFrom(filename);
      identityFromFilename(filename);
      personFromIncompleteFilename(filename);
      looksLikeEvidenceFilename(filename);
      canonicalEvidenceFilename(filename, 'Fuzz Organization');
      validateNewUserSaarFilename(filename);
      disabledSaarFilename(filename);
      filenameIdentityMatches(filename, {last: 'Brown', first: 'Jacob'});
      preserveEvidenceExtension(filename, randomText(500));
      zipFilenameNeedsRework(filename, 'Fuzz Organization');
      const folder = organizationFromFolderPath(`${randomText(100)}/${filename}`, 'Fallback');
      normalizeFilenameOrganization(filename, folder);
      validOrganizationFolderName(randomText(100));
      for (const kind of artifactKinds) filenameMatchesKind(filename, kind);
    });
  }
});

test('fuzzes Official Email selectable-text recovery without accepting unlabeled addresses', () => {
  for (let index = 0; index < 2500; index++) {
    const noise = randomText(500),
      address = `user${index}@example.mil`;
    assert.doesNotThrow(() => officialEmailFromText(noise));
    assert.equal(officialEmailFromText(`${noise} OFFICIAL EMAIL ADDRESS ${address} JOB TITLE`), address);
    assert.equal(officialEmailFromText(`${noise} ${address}`), undefined);
  }
});

test('fuzzes missing SAAR email admission without bypassing manual-entry authorization', () => {
  for (let index = 0; index < 3000; index++) {
    const manualEntryAllowed = index % 3 === 0,
      result = saarEmailAdmission({email: randomText(400), error: randomText(200), manualEntryAllowed});
    if (result.allowed && result.missingOfficialEmail) assert.equal(manualEntryAllowed, true);
    if (result.allowed && !result.missingOfficialEmail)
      assert.match(result.email, /^[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}$/i);
  }
});

test('fuzzes accepted separator variations while preserving ordered identity and artifact matching', () => {
  const nameSeparators = ['_', '_   ', ', ', '   '],
    tokenSeparators = ['_', ' ', '   ', '__', ''];
  for (let index = 0; index < 1000; index++) {
    const nameSeparator = pick(nameSeparators),
      tokenSeparator = pick(tokenSeparators),
      leading = pick(['', ' ', '   ']),
      extension = pick(['.pdf', '.PDF', '.pdf.zip']);
    const cyber = randomCase(
      `${leading}Brown${nameSeparator}Jacob${tokenSeparator}(LM)${tokenSeparator}DoD${tokenSeparator}Cyber${tokenSeparator}Cert${tokenSeparator}26AUG2026${extension}`
    );
    const agreement = randomCase(
      `${leading}Brown${nameSeparator}Jacob${tokenSeparator}(LM)${tokenSeparator}GEN${tokenSeparator}User${tokenSeparator}Agreement${tokenSeparator}26AUG2026${extension}`
    );
    assert.equal(filenameIdentityMatches(cyber, {last: 'Brown', first: 'Jacob'}), true, cyber);
    assert.equal(filenameMatchesKind(cyber, 'DoD Cyber Cert'), true, cyber);
    assert.equal(filenameIdentityMatches(agreement, {last: 'Brown', first: 'Jacob'}), true, agreement);
    assert.equal(filenameMatchesKind(agreement, 'User Agreement'), true, agreement);
  }
});

test('fuzzes organization-prefixed document folders for every supported artifact', () => {
  const organizations = ['LM', 'GOV', 'Boeing', 'GDMS', 'Org With Spaces', 'Org-é', 'A.B-C'];
  for (let index = 0; index < 10000; index++) {
    const organization = pick(organizations),
      kind = pick(artifactKinds),
      folder = organizationArtifactStorageFolder(kind, organization);
    assert.ok(folder, `${organization}: ${kind}`);
    assert.ok(
      folder.endsWith(
        ` ${kind === '8140 Cert Memo' ? '8140 Certification Memo' : kind === 'Privileged User Training Cert' ? 'Privileged User Training' : kind}`
      ),
      folder
    );
    assert.ok(!/[<>:"/\\|?*()]/.test(folder), folder);
  }
});

test('fuzzes malformed PDF and ZIP bytes with controlled validation errors', () => {
  for (let index = 0; index < 1500; index++) {
    const length = Math.floor(random() * 4096),
      bytes = new Uint8Array(length);
    for (let byte = 0; byte < length; byte++) bytes[byte] = Math.floor(random() * 256);
    try {
      const result = inspectEvidenceBytes(`Fuzz_${index}${pick(['.pdf', '.zip', '.PDF', '.ZIP'])}`, bytes);
      assert.ok(result.pdfBytes.length > 0);
    } catch (error) {
      assert.ok(error instanceof Error);
    }
  }
});

test('fuzzes corrupted audit text with controlled integrity errors', async () => {
  for (let index = 0; index < 750; index++)
    try {
      await verifyAuditText(randomText(5000));
    } catch (error) {
      assert.ok(error instanceof Error);
    }
});

test('fuzzes malformed Sync indexes without parser failures', () => {
  for (let index = 0; index < 1500; index++)
    assert.doesNotThrow(() =>
      readSyncIndex(
        index % 3 === 0
          ? randomText(3000)
          : {
              version: pick([0, 1, 2]),
              ruleSetVersion: randomText(40),
              generatedAtUtc: randomText(60),
              files: [
                {
                  path: randomText(),
                  name: randomText(),
                  size: Math.floor((random() - 0.25) * 100000),
                  lastModifiedUnixMs: Math.floor((random() - 0.25) * 2e12),
                  accepted: pick([true, false, 'yes']),
                  error: randomText(400)
                }
              ]
            },
        'rules-1'
      )
    );
});

test('fuzzes collision hashes without misclassifying unavailable or unequal values', () => {
  for (let index = 0; index < 2500; index++) {
    const left = index % 4 === 0 ? undefined : randomText(80),
      right = index % 5 === 0 ? undefined : index % 3 === 0 ? left : randomText(80),
      result = classifyEvidenceCollision(left, right);
    assert.ok(['Exact Duplicate', 'Same-Name Conflict', 'Hash Unavailable'].includes(result));
    if (!left?.trim() || !right?.trim()) assert.equal(result, 'Hash Unavailable');
    else
      assert.equal(
        result,
        left.trim().toLowerCase() === right.trim().toLowerCase() ? 'Exact Duplicate' : 'Same-Name Conflict'
      );
  }
});

test('fuzzes DD2875 XFA dataset values without parser failures or markup leakage', async () => {
  for (let index = 0; index < 125; index++) {
    const pdf = await PDFDocument.create();
    pdf.addPage([100, 100]);
    const value = randomText(1200).replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;'),
      xml = `<xfa:datasets xmlns:xfa="http://www.xfa.org/schema/xfa-data/1.0/"><xfa:data><form1><name1>${value}</name1><page1><Part1><Organization2>${value}</Organization2><Email_Address5>${value}</Email_Address5></Part1></page1></form1></xfa:data></xfa:datasets>`,
      stream = pdf.context.register(pdf.context.flateStream(xml)),
      acro = pdf.context.obj({Fields: [], XFA: pdf.context.obj([PDFString.of('datasets'), stream])});
    pdf.catalog.set(PDFName.of('AcroForm'), pdf.context.register(acro));
    const result = await readSaarFormFields(await pdf.save({useObjectStreams: false}));
    assert.equal(typeof result.fillable, 'boolean');
    assert.ok(!result.organization?.includes('<') && !result.email?.includes('<'));
  }
});

test('fuzzes explicit archive bucket boundaries without age-triggered compliance removal', () => {
  const asOf = new Date(Date.UTC(2026, 8, 10));
  for (let index = 0; index < 20000; index++) {
    const year = 2018 + Math.floor(random() * 9),
      month = Math.floor(random() * 12),
      day = 1 + Math.floor(random() * 28),
      date = new Date(Date.UTC(year, month, day)),
      token = dateToken(date),
      identity = `User${index}_Test${index}_(ORG)`;
    const standard = randomCase(`${identity}_DoD_Cyber_Cert_${token}.pdf.zip`),
      legacy = randomCase(`${identity}_8570_Cert_${token}.pdf`),
      saar = randomCase(`${identity}_GEN_SAAR_${token}.pdf.zip`);
    assert.equal(archiveRetentionDisposition(standard, asOf), expectedArchiveBucket(date, asOf), standard);
    assert.equal(archiveRetentionDisposition(legacy, asOf), expectedArchiveBucket(date, asOf), legacy);
    assert.equal(legacy8570MemoFilename(legacy), true, legacy);
    assert.equal(archiveRetentionDisposition(saar, asOf), expectedArchiveBucket(date, asOf), saar);
  }
});

test('fuzzes deletion ownership so active reassignment is never archived with a duplicate record', () => {
  for (let index = 0; index < 20000; index++) {
    const filename = `Brown${index}_Jacob${index}_(ORG)_DoD_Cyber_Cert_26AUG2026.pdf.zip`,
      canonicalPath = `Organizations/ORG/ORG DoD Cyber Cert/${filename}`,
      variantPath = random() < 0.5 ? canonicalPath.toLowerCase() : canonicalPath.replaceAll('/', '\\');
    const deleting: DeletionEvidenceUser = {
      id: `delete-${index}`,
      last: `Brown${index}`,
      first: `Jacob${index}`,
      organization: 'ORG',
      disabled: false,
      artifacts: []
    };
    const active: DeletionEvidenceUser = {
      id: `active-${index}`,
      last: randomCase(deleting.last),
      first: randomCase(deleting.first),
      organization: randomCase('ORG'),
      disabled: false,
      artifacts: [{kind: 'DoD Cyber Cert', filename, path: variantPath}]
    };
    const inactive: DeletionEvidenceUser = {...active, id: `inactive-${index}`, disabled: true};
    assert.equal(hasActiveDuplicateEvidenceScope(deleting, [deleting, active]), true);
    assert.equal(
      activeUserProtectsEvidenceFromDeletion({kind: 'DoD Cyber Cert', filename, path: canonicalPath}, deleting, [
        deleting,
        active
      ]),
      true
    );
    assert.equal(
      activeUserProtectsEvidenceFromDeletion({kind: 'DoD Cyber Cert', filename, path: canonicalPath}, deleting, [
        deleting,
        inactive
      ]),
      false
    );
    assert.equal(
      activeUserProtectsEvidenceFromDeletion(
        {kind: 'DoD Cyber Cert', filename, path: `Organizations/ORG/DoD Cyber Cert/Other_${filename}`},
        deleting,
        [deleting, active]
      ),
      false
    );
  }
});

test('fuzzes tolerant filename inputs through canonical storage-gate round trips', () => {
  const templates = [
    (separator: string, date: string) =>
      `Brown${separator}Jacob${separator}(LM)${separator}DoD${separator}Cyber${separator}Cert${separator}${date}.pdf`,
    (separator: string, date: string) =>
      `Brown${separator}Jacob${separator}(LM)${separator}GEN${separator}User${separator}Agreement${separator}${date}.pdf.zip`,
    (separator: string, date: string) =>
      `Brown${separator}Jacob${separator}(LM)${separator}8140${separator}Cert${separator}Memo${separator}${date}.pdf`,
    (separator: string, date: string) =>
      `Brown${separator}Jacob${separator}(LM)${separator}PRIV${separator}User${separator}Training${separator}${date}.pdf.zip`,
    (separator: string, date: string) =>
      `Brown${separator}Jacob${separator}(LM)${separator}DTA${separator}Training${separator}Cert${separator}${date}.pdf`
  ];
  for (let index = 0; index < 10000; index++) {
    const raw = randomCase(
        pick(templates)(pick(['_', ' ', '   ', ', ', '__']), pick(['26AUG2026', '20260826', '08262026', 'AUG262026']))
      ),
      canonical = canonicalEvidenceFilename(raw, 'LM');
    assert.ok(canonical, raw);
    assert.equal(evidenceFilenamePassesStorageGate(canonical, 'LM'), true, canonical);
    assert.equal(filenameIdentityMatches(canonical, {last: 'Brown', first: 'Jacob'}), true, canonical);
  }
});
