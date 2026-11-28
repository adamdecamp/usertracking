import assert from 'node:assert/strict';
import test from 'node:test';
import {createOrganizationStatusPackage,parseOrganizationStatusPackage} from '../app/organization-status-package.ts';
import {organizationStatusPayload} from '../app/application/organization-share-email.ts';
import {offlineSnapshotRecords} from '../app/application/offline-snapshot.ts';
import {decodeRequirementPolicy} from '../app/domain/requirement-policy.ts';
import {registerSystemTimeZones} from '../app/compliance-time-zone.ts';
import type {SystemRecord,UserRecord} from '../app/domain/tracker-models.ts';

// Synthetic records only; no operational data.
registerSystemTimeZones([{id:'s1',timeZone:'UTC'}]);
const requirementPolicy=decodeRequirementPolicy({requirements:[{kind:'SAAR',audience:'All Users'},{kind:'Badge Training',audience:'All Users',renewalMonths:6}],customTypes:[{name:'Badge Training',code:'Badge_Training'}],dueSoonDays:45,typeLabels:[{kind:'SAAR',label:'Access Request'}]})!;
const system:SystemRecord={id:'s1',name:'Synthetic',type:'Test',organization:'GOV',archived:false,timeZone:'America/Denver',requirementPolicy};
const users:UserRecord[]=[{id:'u1',systemId:'s1',organization:'GOV',affiliatedOrganizations:[],last:'Ames',first:'Test',middle:'',email:'ames@example.test',disabled:false,roles:['General'],privilegedUsernames:[],privilegedTypes:[],artifacts:[{kind:'Badge Training',filename:'Ames_Test_(GOV)_Badge_Training_01MAR2026.pdf.zip'}]}];
const asOf=new Date('2026-11-27T12:00:00Z');

test('a status file carries its system’s rules and time zone, so its reader judges compliance the same way',async()=>{
 const created=await createOrganizationStatusPackage(organizationStatusPayload(system,users,'GOV',asOf)),parsed=await parseOrganizationStatusPackage(JSON.stringify(created));
 assert.deepEqual(parsed.payload.system.requirementPolicy,requirementPolicy,'the integrity check passes with the settings included');
 assert.equal(parsed.payload.system.timeZone,'America/Denver');
 const offline=offlineSnapshotRecords(parsed.payload).system;
 assert.deepEqual(offline.requirementPolicy,requirementPolicy);assert.equal(offline.timeZone,'America/Denver');
});

test('a status file from a system on the built-in rules is unchanged, and damaged settings are refused',async()=>{
 const plain=organizationStatusPayload({...system,requirementPolicy:undefined,timeZone:undefined},users,'GOV',asOf);
 assert.deepEqual(Object.keys(plain.system),['id','name','type'],'nothing new is written');
 const created=await createOrganizationStatusPackage(organizationStatusPayload(system,users,'GOV',asOf));
 const damaged=structuredClone(created) as {payload:{system:{requirementPolicy:{requirements:unknown[]}}}};damaged.payload.system.requirementPolicy.requirements=[];
 await assert.rejects(parseOrganizationStatusPackage(JSON.stringify(damaged)),/evidence requirements in this snapshot are invalid/);
 const zoned=structuredClone(created) as {payload:{system:{timeZone:string}}};zoned.payload.system.timeZone='Not/AZone';
 await assert.rejects(parseOrganizationStatusPackage(JSON.stringify(zoned)),/time zone in this snapshot is invalid/);
 const edited=structuredClone(created) as {payload:{system:{requirementPolicy:{dueSoonDays:number}}}};edited.payload.system.requirementPolicy.dueSoonDays=90;
 await assert.rejects(parseOrganizationStatusPackage(JSON.stringify(edited)),/SHA-256 integrity check/,'changed settings fail the integrity check');
});
