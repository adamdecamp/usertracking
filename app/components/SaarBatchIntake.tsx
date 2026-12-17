'use client';

import {useState, type Ref} from 'react';
import type {ReceivedSaarRow} from '../application/saar-batch-intake';
import type {OrganizationContact} from '../domain/organization-contacts';
import type {OrganizationNoticePolicy} from '../domain/organization-notice-policy';
import {
  delegationEmailFor,
  newSaarRequestProblems,
  type NewSaarRequest,
  type SaarDesignationCode
} from '../domain/saar-requests';
import {saarStageLabels} from '../domain/saar-stages';
import {OrganizationRecipientPicker} from './OrganizationRecipientPicker';

const designations: SaarDesignationCode[] = ['MIL', 'CIV', 'CTR'];

export type SaarBatchIntakeProps = {
  rows: readonly ReceivedSaarRow[];
  organizations: readonly string[];
  contacts: readonly OrganizationContact[];
  /** Group emails from Direct User Email, offered with a delegated organization's contacts. */
  noticePolicies?: readonly OrganizationNoticePolicy[] | undefined;
  busy: boolean;
  onStart: (rows: ReceivedSaarRow[]) => void;
  onCancel: () => void;
  /** Lets the parent mark this form's fields saved once its requests start. */
  formRef?: Ref<HTMLFormElement>;
};

/**
 * Reviews a batch of received SAARs before their requests start: one row per file with what RAPTOR read, editable
 * organization, designation, access and who creates the account. "Account Created By" can be set for every row at once.
 */
export function SaarBatchIntake({
  rows: initial,
  organizations,
  contacts,
  noticePolicies = [],
  busy,
  onStart,
  onCancel,
  formRef
}: SaarBatchIntakeProps) {
  const [rows, setRows] = useState(() => [...initial]),
    [privileged, setPrivileged] = useState<Record<number, string>>({});
  const withTypes = (row: ReceivedSaarRow, index: number): ReceivedSaarRow =>
    row.input
      ? {
          ...row,
          input: {
            ...row.input,
            privilegedTypes:
              row.input.accountType === 'Privileged'
                ? (privileged[index] ?? '')
                    .split(',')
                    .map(value => value.trim())
                    .filter(Boolean)
                : []
          }
        }
      : row;
  const prepared = rows.map(withTypes),
    chosen = prepared.filter(row => row.include && row.input),
    blocked = chosen.filter(row => newSaarRequestProblems(row.input!).length > 0).length;
  const update = (index: number, change: (input: NewSaarRequest) => NewSaarRequest) =>
    setRows(current =>
      current.map((row, at) => (at === index && row.input ? {...row, input: change(row.input)} : row))
    );
  const creatorFor =
    (value: string) =>
    (input: NewSaarRequest): NewSaarRequest => {
      const {delegatedTo: _old, ...rest} = input;
      void _old;
      return value ? {...rest, delegatedTo: {organization: value, email: delegationEmailFor(contacts, value)}} : rest;
    };
  const setAllCreators = (value: string) =>
    setRows(current => current.map(row => (row.input ? {...row, input: creatorFor(value)(row.input)} : row)));
  return (
    <form
      ref={formRef}
      className="saar-batch-intake"
      aria-label="Start from Received SAARs"
      onSubmit={event => {
        event.preventDefault();
        onStart(prepared);
      }}
    >
      <h3>Start from Received SAARs</h3>
      <p className="hint">
        Check what RAPTOR read from each SAAR, set who creates each account, and start the requests. Files that cannot
        start are listed with the reason and left out.
      </p>
      <div className="directory-actions">
        <label>
          <span>Account Created By (every row)</span>
          <select
            aria-label="Account Created By for every row"
            defaultValue="-"
            disabled={busy}
            onChange={event => {
              if (event.target.value !== '-') setAllCreators(event.target.value);
            }}
          >
            <option value="-">Choose…</option>
            <option value="">System owner</option>
            {organizations.map(organization => (
              <option key={organization} value={organization}>
                {organization}
              </option>
            ))}
          </select>
        </label>
      </div>
      <table className="saar-request-table saar-batch-table">
        <thead>
          <tr>
            <th scope="col">Start</th>
            <th scope="col">SAAR</th>
            <th scope="col">Organization</th>
            <th scope="col">MIL / CIV / CTR</th>
            <th scope="col">Access</th>
            <th scope="col">Account Created By</th>
          </tr>
        </thead>
        <tbody>
          {rows.map((row, index) => {
            // The same row as prepared[index]: withTypes keeps the input exactly when the row has one.
            const input = row.input,
              typedInput = withTypes(row, index).input,
              label = input ? `${input.person.last}, ${input.person.first}` : row.file,
              problems = row.include && typedInput ? newSaarRequestProblems(typedInput) : [];
            return (
              <tr key={`${index}:${row.file}`}>
                <td>
                  <input
                    type="checkbox"
                    aria-label={`Start ${label}`}
                    checked={row.include}
                    disabled={busy || !input || !!row.problem}
                    onChange={event =>
                      setRows(current =>
                        current.map((item, at) => (at === index ? {...item, include: event.target.checked} : item))
                      )
                    }
                  />
                </td>
                <th scope="row">
                  {input ? (
                    <>
                      {label}
                      {input.userId ? '' : ' · new person'}
                      <br />
                      <small>{input.person.email}</small>
                      <br />
                    </>
                  ) : null}
                  <small>
                    {row.file}
                    {row.received &&
                      `: signed ${row.received.signedStages.map(stage => saarStageLabels[stage]).join(', ') || 'nothing mapped'}; next ${row.received.next === 'complete' ? 'close out' : saarStageLabels[row.received.next]}`}
                  </small>
                  {row.problem && (
                    <>
                      <br />
                      <small className="saar-batch-problem">{row.problem}</small>
                    </>
                  )}
                  {problems.length > 0 && (
                    <>
                      <br />
                      <small className="saar-batch-problem">{problems.join(' ')}</small>
                    </>
                  )}
                </th>
                <td>
                  {input && (
                    <select
                      aria-label={`Organization for ${label}`}
                      value={input.person.organization}
                      disabled={busy}
                      onChange={event => {
                        const organization = event.target.value;
                        update(index, value => ({...value, person: {...value.person, organization}}));
                      }}
                    >
                      <option value="">
                        {row.received?.formOrganization
                          ? `Form says ${row.received.formOrganization}; choose…`
                          : 'Choose…'}
                      </option>
                      {organizations.map(organization => (
                        <option key={organization} value={organization}>
                          {organization}
                        </option>
                      ))}
                    </select>
                  )}
                </td>
                <td>
                  {input && (
                    <select
                      aria-label={`MIL / CIV / CTR for ${label}`}
                      value={input.person.designation}
                      disabled={busy}
                      onChange={event => {
                        const designation = event.target.value as SaarDesignationCode;
                        update(index, value => ({...value, person: {...value.person, designation}}));
                      }}
                    >
                      <option value="">Choose…</option>
                      {designations.map(value => (
                        <option key={value} value={value}>
                          {value}
                        </option>
                      ))}
                    </select>
                  )}
                </td>
                <td>
                  {input && (
                    <>
                      <select
                        aria-label={`Account Type for ${label}`}
                        value={input.accountType}
                        disabled={busy}
                        onChange={event => {
                          const accountType = event.target.value as NewSaarRequest['accountType'];
                          update(index, value => ({...value, accountType}));
                        }}
                      >
                        <option>General</option>
                        <option>Privileged</option>
                      </select>
                      {input.accountType === 'Privileged' && (
                        <input
                          aria-label={`Privileged Types for ${label}`}
                          placeholder="Admin, CM"
                          value={privileged[index] ?? ''}
                          maxLength={2000}
                          disabled={busy}
                          onChange={event => {
                            const text = event.target.value;
                            setPrivileged(current => ({...current, [index]: text}));
                          }}
                        />
                      )}
                    </>
                  )}
                </td>
                <td>
                  {input && (
                    <>
                      <select
                        aria-label={`Account Created By for ${label}`}
                        value={input.delegatedTo?.organization ?? ''}
                        disabled={busy}
                        onChange={event => update(index, creatorFor(event.target.value))}
                      >
                        <option value="">System owner</option>
                        {organizations.map(organization => (
                          <option key={organization} value={organization}>
                            {organization}
                          </option>
                        ))}
                      </select>
                      {input.delegatedTo && (
                        <input
                          type="email"
                          aria-label={`Return Email for ${label}`}
                          placeholder="Return email"
                          value={input.delegatedTo.email}
                          maxLength={254}
                          disabled={busy}
                          onChange={event => {
                            const email = event.target.value;
                            update(index, value => ({
                              ...value,
                              delegatedTo: {organization: value.delegatedTo?.organization ?? '', email}
                            }));
                          }}
                        />
                      )}
                      {input.delegatedTo && (
                        <OrganizationRecipientPicker
                          contacts={contacts}
                          noticePolicies={noticePolicies}
                          organization={input.delegatedTo.organization}
                          purpose={`the Return Email for ${label}`}
                          disabled={busy}
                          compact
                          onPick={email =>
                            update(index, value => ({
                              ...value,
                              delegatedTo: {organization: value.delegatedTo?.organization ?? '', email}
                            }))
                          }
                        />
                      )}
                    </>
                  )}
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
      <div className="form-actions">
        {blocked > 0 && (
          <span className="hint">
            {blocked} chosen row{blocked === 1 ? ' needs' : 's need'} a fix or must be left out.
          </span>
        )}
        <button type="button" disabled={busy} onClick={onCancel}>
          Cancel
        </button>
        <button type="submit" className="primary" disabled={busy || !chosen.length || blocked > 0}>
          {busy ? 'Starting…' : `Start ${chosen.length} Request${chosen.length === 1 ? '' : 's'}`}
        </button>
      </div>
    </form>
  );
}
