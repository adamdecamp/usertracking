'use client';

import {useEffect, useRef, useState} from 'react';
import {RoleChecks} from './RoleChecks';
import {existingOrganizationName} from '../organization-name';
import {EvidenceFilePicker} from './EvidenceFilePicker';
import {isDateRecordedKind} from '../domain/training-completions';
import {notify} from './NotificationCenter';
import {InputError} from '../input-error';
import {
  derivedAffiliatedOrganizations,
  parseAffiliatedOrganizations,
  withSaarDesignationAffiliation
} from '../affiliated-organization-utils';
import {oneLineText as oneLine} from '../error-utils';
import {changeDescription} from '../domain/change-description';
import {acceptsEvidenceExtension, evidenceFileLimit} from '../evidence-validation';
import {
  disabledSaarFilename,
  manualEvidenceTarget,
  saarStoredLabelChange,
  validateNewUserSaarFilename,
  type ManualEvidenceSource
} from '../filename-utils';
import {manualSaarPrefill} from '../manual-saar-utils';
import {needsElevatedRole, requiredKinds} from '../user-status-utils';
import {
  parsePrivilegedUsernames,
  privilegedTypesFromUsernames,
  validPrivilegedUsername
} from '../privileged-type-utils';
import {readSaarFile} from '../application/saar-reader';
import {addUserDuplicateEmailMessage, addUserDuplicatePersonMessage} from '../application/user-identity-duplicate';
import {addUserBlockers, manualAddEvidenceGate} from '../user-update-utils';
import {saarAccountMetadata} from '../workflow-utils';
import type {Artifact, SystemRecord, UserRecord} from '../domain/tracker-models';
import {
  mergeExtractionProvenance,
  operatorProvenance,
  saarExtractionProvenance
} from '../application/extraction-provenance';
import {appendAudit, currentActor, reportOperationalError, rootFor} from '../storage-session';
import {warnAuditFailure} from '../system-storage';
import {refusalAfterStoring} from '../application/commit-save-guard';
import {storeEvidenceArtifact, validateManualEvidenceSelection} from '../evidence-storage';
import {showOperationalError, uid, validEmail} from '../page-helpers';

export function AddUser({
  system,
  organizations = [],
  existingUsers = [],
  beforeStore,
  onAdd,
  initialSaar,
  onInitialSaarUsed
}: {
  system: SystemRecord;
  organizations?: string[] | undefined;
  /** The user records already in this system, Active and Disabled. */
  existingUsers?:
    readonly Pick<UserRecord, 'email' | 'last' | 'first' | 'organization' | 'disabled' | 'accountStatus'>[] | undefined;
  /** Throws while a Commit runs, which would refuse the new user: called before each document is stored. */
  beforeStore: () => void;
  /** Saves the new user in the records and closes this window; throws when it could not be saved. */
  onAdd: (u: UserRecord) => Promise<void>;
  /** A completed SAAR handed over from SAAR Requests > File on User Record / Add User and File SAAR. */ initialSaar?:
    File | undefined;
  onInitialSaarUsed?: (() => void) | undefined;
}) {
  const [u, setU] = useState<UserRecord>({
      id: uid(),
      systemId: system.id,
      organization: '',
      affiliatedOrganizations: [],
      last: '',
      first: '',
      middle: '',
      email: '',
      disabled: false,
      roles: ['General'],
      privilegedUsernames: [],
      privilegedTypes: [],
      artifacts: []
    }),
    [affiliatedOrganizationText, setAffiliatedOrganizationText] = useState(''),
    [privilegedAccountText, setPrivilegedAccountText] = useState(''),
    [uploads, setUploads] = useState<Record<string, File>>({}),
    [uploadSources, setUploadSources] = useState<Record<string, ManualEvidenceSource>>({}),
    [saving, setSaving] = useState(false),
    [saarPrefill, setSaarPrefill] = useState<{state: 'reading' | 'ready' | 'error'; message: string} | null>(null),
    [missingEvidenceOverride, setMissingEvidenceOverride] = useState(false),
    [overrideJustification, setOverrideJustification] = useState(''),
    saarReadSequence = useRef(0),
    // The form as it stands now. Reading a SAAR takes a moment, and the operator may keep typing meanwhile.
    latestUser = useRef(u),
    set = (k: keyof UserRecord, v: unknown) =>
      setU(current => {
        const field = ['last', 'first', 'middle'].includes(k)
          ? 'identity'
          : k === 'organization'
            ? 'organization'
            : k === 'email'
              ? 'officialEmail'
              : undefined;
        return {
          ...current,
          [k]: v,
          ...(field
            ? {
                extractionProvenance: operatorProvenance(current.extractionProvenance, {
                  [field]: `${String(k)} entered or edited by the operator.`
                })
              }
            : {})
        };
      }),
    required = requiredKinds(u),
    // Training recorded by date (DTA Training) has no file here; record its date on the User Record after adding.
    fileKinds = required.filter(kind => !isDateRecordedKind(kind)),
    dateKinds = required.filter(isDateRecordedKind),
    needsPrivilegedAccount = u.roles.includes('Privileged'),
    evidenceGate = manualAddEvidenceGate({
      requiredKinds: fileKinds,
      selectedKinds: Object.keys(uploads),
      overrideSelected: missingEvidenceOverride,
      overrideComment: overrideJustification
    }),
    missingSupportingKinds = evidenceGate.missingKinds.filter(kind => kind !== 'SAAR'),
    // Worked out on every render from the user as it stands, the same way Add User stores it, so editing the name,
    // organization, Access Roles or privileged usernames after choosing a file never leaves a stale stored name.
    storedUser = {...u, organization: existingOrganizationName(u.organization, organizations)},
    uploadTargets: Record<string, string | undefined> = Object.fromEntries(
      fileKinds.flatMap(kind => {
        const source = uploadSources[kind];
        return source ? [[kind, manualEvidenceTarget(storedUser, kind, source)]] : [];
      })
    ),
    unnameableKinds = fileKinds.filter(kind => uploads[kind] && uploadSources[kind] && !uploadTargets[kind]),
    saarLabelChange = uploadSources.SAAR
      ? saarStoredLabelChange(uploadSources.SAAR.filename, uploadTargets.SAAR)
      : undefined,
    complete =
      !!u.last &&
      !!u.first &&
      !!u.organization &&
      validEmail(u.email) &&
      (!needsPrivilegedAccount ||
        (u.privilegedUsernames.length > 0 && u.privilegedUsernames.every(validPrivilegedUsername))) &&
      evidenceGate.allowed &&
      unnameableKinds.length === 0;
  useEffect(() => {
    latestUser.current = u;
  }, [u]);
  function setRoles(roles: string[]) {
    if (!needsElevatedRole(roles)) setPrivilegedAccountText('');
    setU(current => ({
      ...(needsElevatedRole(roles)
        ? {...current, roles}
        : {...current, roles, privilegedUsernames: [], privilegedTypes: []}),
      extractionProvenance: operatorProvenance(current.extractionProvenance, {
        accountType: 'Access Role selected by the operator.'
      })
    }));
  }
  function setPrivilegedAccounts(value: string) {
    setPrivilegedAccountText(value);
    const privilegedUsernames = parsePrivilegedUsernames(value);
    setU(current => ({
      ...current,
      privilegedUsernames,
      privilegedTypes: privilegedTypesFromUsernames(privilegedUsernames),
      extractionProvenance: operatorProvenance(current.extractionProvenance, {
        accountType: 'Privileged account types derived from operator-entered usernames.'
      })
    }));
  }
  async function selectUpload(kind: string, file: File) {
    try {
      if (kind !== 'SAAR') {
        const {pdfName} = await validateManualEvidenceSelection(u, kind, file);
        setUploads(current => ({...current, [kind]: file}));
        setUploadSources(current => ({...current, [kind]: {filename: file.name, pdfName}}));
        return;
      }
      if (disabledSaarFilename(file.name)) {
        setSaarPrefill({
          state: 'error',
          message:
            'This SAAR is marked DISABLED and cannot be used to add a user. To keep it, place it at the top of its organization folder and run Sync, which moves it to the SAAR Archive.'
        });
        return;
      }
      const sequence = ++saarReadSequence.current;
      setSaarPrefill({state: 'reading', message: 'Reading the SAAR…'});
      const read = await readSaarFile(file);
      if (sequence !== saarReadSequence.current) return;
      const prefill = manualSaarPrefill(file.name, read, read.pdfName),
        filenameValidation = validateNewUserSaarFilename(file.name, {
          identity: prefill.last && prefill.first ? {last: prefill.last, first: prefill.first} : undefined,
          organization: prefill.organization || undefined
        }),
        detected = filenameValidation.valid
          ? saarAccountMetadata(filenameValidation.role, filenameValidation.privilegedTypes)
          : undefined,
        // Fill in from the SAAR on top of the form as it stands, so what the operator typed while the SAAR was read
        // is kept wherever the SAAR has no value of its own.
        withSaar = (current: UserRecord): UserRecord => {
          const organization = prefill.organization || current.organization,
            email = prefill.email || current.email;
          return {
            ...current,
            last: prefill.last || current.last,
            first: prefill.first || current.first,
            middle: prefill.middle || current.middle,
            organization,
            email,
            affiliatedOrganizations: read.designation
              ? withSaarDesignationAffiliation(current.affiliatedOrganizations, read.designation)
              : derivedAffiliatedOrganizations({...current, organization, email}),
            ...(detected ? {roles: detected.roles, privilegedTypes: detected.privilegedTypes} : {})
          };
        },
        populated = [
          prefill.last && 'name',
          prefill.organization && 'organization',
          prefill.email && 'Official Email',
          read.designation && `${read.designation} designation`
        ].filter(Boolean),
        {pdfName} = await validateManualEvidenceSelection(withSaar(latestUser.current), kind, file);
      // The check above also takes a moment, so the SAAR is applied to the form as it stands once it finishes. The
      // "will be stored as" line is worked out from the form on every render, so it needs no second check.
      setU(current => {
        const next = withSaar(current);
        return {
          ...next,
          extractionProvenance: mergeExtractionProvenance(
            next.extractionProvenance,
            saarExtractionProvenance(read, file.name, next.organization)
          )
        };
      });
      setUploads(current => ({...current, [kind]: file}));
      setUploadSources(current => ({...current, [kind]: {filename: file.name, pdfName}}));
      if (read.error && !read.manualEntryAllowed) {
        setSaarPrefill({
          state: 'error',
          message: `${populated.length ? `Filled in ${populated.join(', ')} where available. ` : ''}${read.error}`
        });
        return;
      }
      if (read.manualEntryAllowed) {
        setSaarPrefill({
          state: 'ready',
          message: `${populated.length ? `Filled in ${populated.join(', ')}. ` : ''}The SAAR email field is blank or invalid. Enter Official Email below.`
        });
        return;
      }
      setSaarPrefill({
        state: 'ready',
        message: populated.length
          ? `Filled in ${populated.join(', ')} from the SAAR and its filename.`
          : 'The SAAR was read, but no name, organization, Official Email, or Designation of Person could be filled in from it.'
      });
    } catch (error) {
      const reported = await reportOperationalError(
        `${kind} upload validation failed while adding a user.`,
        error,
        system.id,
        {fallback: 'Document Renamer could not validate this upload.'}
      );
      if (kind === 'SAAR') setSaarPrefill({state: 'error', message: reported.detail});
      notify(reported.message, 'error', `${kind} Upload Validation Failed`);
    }
  }
  const usedInitialSaar = useRef(false);
  useEffect(() => {
    if (initialSaar && !usedInitialSaar.current) {
      usedInitialSaar.current = true;
      onInitialSaarUsed?.();
      void selectUpload('SAAR', initialSaar);
    }
  });
  async function submit() {
    const root = rootFor(system.id);
    if (!root) {
      notify(
        `Map the system folder for ${system.name} before adding a user. Documents and the audit log are kept in that folder.`,
        'warning',
        'System Folder Required'
      );
      return;
    }
    setSaving(true);
    const artifacts: Artifact[] = [];
    try {
      const decision = manualAddEvidenceGate({
          requiredKinds: fileKinds,
          selectedKinds: Object.keys(uploads),
          overrideSelected: missingEvidenceOverride,
          overrideComment: overrideJustification
        }),
        saar = uploads.SAAR;
      if (!decision.allowed)
        throw new InputError(
          decision.missingKinds.includes('SAAR')
            ? 'A completed SAAR is required to create a user record and cannot be overridden.'
            : 'Add every other required document, or check Override Missing Supporting Documents and enter a justification.'
        );
      if (!saar) throw new InputError('A completed SAAR is required to create a user record and cannot be overridden.');
      if (disabledSaarFilename(saar.name))
        throw new InputError('A SAAR marked DISABLED is archive-only and cannot be attached to a new user record.');
      const duplicatePerson = addUserDuplicatePersonMessage(u, existingUsers);
      if (duplicatePerson) throw new InputError(duplicatePerson);
      const duplicateEmail = addUserDuplicateEmailMessage(u.email, existingUsers);
      if (duplicateEmail) throw new InputError(duplicateEmail);
      const uploaded = fileKinds.flatMap(kind => {
        const file = uploads[kind];
        return file ? [{kind, file}] : [];
      });
      let total = 0;
      for (const {kind, file} of uploaded) {
        if (!acceptsEvidenceExtension(file.name))
          throw new InputError(`${kind}: select a PDF or a ZIP containing one PDF.`);
        if (file.size > evidenceFileLimit) throw new InputError(`${file.name} exceeds the 100 MB file limit.`);
        total += file.size;
      }
      if (total > 250 * 1024 * 1024) throw new InputError('The uploaded documents exceed the 250 MB per-user limit.');
      const saarEmail = await readSaarFile(saar);
      if (saarEmail.error && !saarEmail.manualEntryAllowed) throw new InputError(`SAAR: ${saarEmail.error}`);
      if (saarEmail.email && saarEmail.email.toLowerCase() !== u.email.trim().toLowerCase())
        throw new InputError('Official Email must match the value in the uploaded SAAR.');
      const emailSource = saarEmail.email
          ? 'verified from the uploaded SAAR'
          : 'entered manually because the uploaded SAAR Official Email field was blank or invalid',
        user: UserRecord = {...u, organization: existingOrganizationName(u.organization, organizations)};
      for (const {kind, file} of uploaded) {
        beforeStore();
        artifacts.push(await storeEvidenceArtifact(root, user, kind, file, 'Manual Add'));
      }
      const cleanJustification = oneLine(decision.justification),
        overrideDetail = decision.overrideApplied
          ? `; missing evidence override for ${decision.missingKinds.join(', ')}; justification: ${cleanJustification}`
          : '',
        record: UserRecord = {
          ...user,
          email: u.email.trim(),
          artifacts,
          changes: [
            {
              timestamp: new Date().toISOString(),
              actor: currentActor(),
              action: decision.overrideApplied ? 'Add user with missing evidence override' : 'Add user',
              description: changeDescription(
                `Initial access record created; Official Email ${emailSource}${overrideDetail}`
              ),
              rolesBefore: [],
              rolesAfter: [...u.roles],
              files: artifacts.map(a => a.filename)
            }
          ]
        };
      // The record first: a user that could not be saved leaves no line.
      await onAdd(record);
      warnAuditFailure(
        await appendAudit(
          `ADD USER${decision.overrideApplied ? ' WITH MISSING EVIDENCE OVERRIDE' : ''}: ${u.last}, ${u.first}; roles ${u.roles.join(', ')}; privileged usernames ${u.privilegedUsernames.join(', ') || 'none'}; Official Email ${emailSource}; stored ${artifacts.length} validated PDF evidence files${overrideDetail}; ${system.name}`,
          system.id
        )
      );
    } catch (error) {
      if (error instanceof InputError) {
        notify(error.message, 'warning', 'Check the New User');
        return;
      }
      await showOperationalError(
        `Add user failed for ${u.last || 'unknown'}, ${u.first || 'unknown'}.`,
        refusalAfterStoring(error, artifacts, 'add the user again'),
        system.id,
        {fallback: 'Unable to validate and store the uploaded PDF evidence.'}
      );
    } finally {
      setSaving(false);
    }
  }
  return (
    <>
      <p className="eyebrow">User Directory</p>
      <h2>Add User</h2>
      {/* The SAAR comes first: reading it fills in the details below, so there is less to type. */}
      <h3>1. Add the Signed SAAR</h3>
      <p className="hint">Drop the SAAR here or choose it with File Explorer. Its details fill in the form below.</p>
      <div className="artifact-list upload-list add-user-saar">
        {fileKinds
          .filter(kind => kind === 'SAAR')
          .map(kind => (
            <EvidenceFilePicker
              key={kind}
              kind={kind}
              file={uploads[kind]}
              canonicalName={uploadTargets[kind]}
              nameWarning={saarLabelChange}
              onFile={file => selectUpload(kind, file)}
            />
          ))}
      </div>
      {saarPrefill && <p className={`saar-prefill ${saarPrefill.state}`}>{saarPrefill.message}</p>}
      <h3>2. Check the Details</h3>
      <div className="form-grid">
        <label>
          <span>
            Last Name<span className="required-marker">(required)</span>
          </span>
          <input aria-required="true" maxLength={100} value={u.last} onChange={e => set('last', e.target.value)} />
        </label>
        <label>
          <span>
            First Name<span className="required-marker">(required)</span>
          </span>
          <input aria-required="true" maxLength={100} value={u.first} onChange={e => set('first', e.target.value)} />
        </label>
        <label>
          Middle Initial
          <input maxLength={1} value={u.middle} onChange={e => set('middle', e.target.value)} />
        </label>
        <label>
          <span>
            Organization<span className="required-marker">(required)</span>
          </span>
          <input
            aria-required="true"
            maxLength={200}
            list="add-user-organizations"
            value={u.organization}
            onChange={e => set('organization', e.target.value)}
          />
          <datalist id="add-user-organizations">
            {organizations.map(value => (
              <option key={value} value={value} />
            ))}
          </datalist>
          <small>Sets this user&apos;s document folder and file names.</small>
        </label>
        <label className="span2">
          Affiliated Organization(s)
          <input
            maxLength={4000}
            value={affiliatedOrganizationText}
            onChange={e => {
              setAffiliatedOrganizationText(e.target.value);
              set('affiliatedOrganizations', parseAffiliatedOrganizations(e.target.value));
            }}
            placeholder="Agency, division, contractor, subcontractor"
          />
          <small>
            Optional. Separate multiple values with commas or semicolons. These values are searchable and do not move
            documents.
          </small>
        </label>
        <label className="span2">
          <span>
            Official Email<span className="required-marker">(required)</span>
          </span>
          <input
            aria-required="true"
            maxLength={254}
            type="email"
            value={u.email}
            onChange={e => set('email', e.target.value)}
          />
          <small>
            Read from the SAAR when its email field is filled in. Type it here if that field is blank or invalid.
          </small>
        </label>
        <RoleChecks value={u.roles} onChange={setRoles} />
        <label>
          <span>
            Privileged Username(s)
            {needsPrivilegedAccount && <span className="required-marker">(required)</span>}
          </span>
          <input
            maxLength={2000}
            aria-required={needsPrivilegedAccount}
            disabled={!needsPrivilegedAccount}
            placeholder="username_admin, username_dta"
            value={privilegedAccountText}
            onChange={e => setPrivilegedAccounts(e.target.value)}
          />
          <small>
            Use username_type. Separate multiple accounts with commas. DTA and S-DTA are Privileged User Types.
          </small>
        </label>
        <label>
          Derived PRIV User Type(s)
          <input readOnly value={u.privilegedTypes.join(', ')} placeholder="Derived from the Username Suffix" />
        </label>
      </div>
      {fileKinds.some(kind => kind !== 'SAAR') && (
        <>
          <h3>3. Add the Other Required Documents</h3>
          <div className="artifact-list upload-list">
            {fileKinds
              .filter(kind => kind !== 'SAAR')
              .map(kind => (
                <EvidenceFilePicker
                  key={kind}
                  kind={kind}
                  file={uploads[kind]}
                  canonicalName={uploadTargets[kind]}
                  onFile={file => selectUpload(kind, file)}
                />
              ))}
          </div>
        </>
      )}
      {dateKinds.length > 0 && (
        <p className="hint">
          {dateKinds.join(', ')} is recorded by completion date, not by file. After adding the user, enter the date in
          their User Record. Until then it shows Missing.
        </p>
      )}
      {missingSupportingKinds.length > 0 && (
        <div className="change-box">
          <label className="span2">
            <span>
              <input
                type="checkbox"
                checked={missingEvidenceOverride}
                onChange={e => {
                  setMissingEvidenceOverride(e.target.checked);
                  if (!e.target.checked) setOverrideJustification('');
                }}
              />{' '}
              Override Missing Supporting Documents
            </span>
            <small>
              Create the user now and leave these requirements marked Missing: {missingSupportingKinds.join(', ')}. A
              SAAR is always required and cannot be overridden.
            </small>
          </label>
          {missingEvidenceOverride && (
            <label className="span2">
              Override Justification
              <textarea
                required
                maxLength={500}
                value={overrideJustification}
                onChange={e => setOverrideJustification(e.target.value)}
                placeholder="Explain why the user must be added before the missing documents are available."
              />
            </label>
          )}
        </div>
      )}
      <p className="hint">
        Files go to the {system.name} system folder under Organizations / organization, in that organization&apos;s
        folder for each document type (for example, &lt;organization&gt; SAAR), under the standard name shown for each
        file.
      </p>
      <div className="dialog-actions">
        {!saving && (!complete || saarPrefill?.state === 'reading') && (
          <p className="add-user-blockers" role="status">
            Still needed to add this user:{' '}
            {addUserBlockers({
              last: u.last,
              first: u.first,
              organization: u.organization,
              emailValid: validEmail(u.email),
              privilegedNeeded: needsPrivilegedAccount,
              privilegedValid: u.privilegedUsernames.length > 0 && u.privilegedUsernames.every(validPrivilegedUsername),
              missingKinds: evidenceGate.missingKinds,
              overrideSelected: missingEvidenceOverride,
              overrideComment: overrideJustification,
              saarReading: saarPrefill?.state === 'reading',
              unnameableKinds
            }).join('; ')}
            .
          </p>
        )}
        <button
          className="primary full"
          disabled={!complete || saving || saarPrefill?.state === 'reading'}
          onClick={() => void submit()}
        >
          {saving ? 'Validating and Storing…' : 'Add User'}
        </button>
      </div>
    </>
  );
}
