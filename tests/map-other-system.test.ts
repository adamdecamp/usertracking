import assert from 'node:assert/strict';
import test from 'node:test';
import {readPageSource} from './page-source.ts';

// Map Folder for a system other than the open one used to switch the active system without publishing the open system's
// workspace or releasing its editor lease, so other operators stayed locked out of it and its changes sat unpublished.
const page=readPageSource(),start=page.indexOf('async function mapFolder('),mapping=page.slice(start,page.indexOf('async function scan(',start));

test('mapping another system’s folder publishes and releases the open system first, like switching systems',()=>{
 assert.ok(start>=0);
 const leave=mapping.slice(mapping.indexOf('const leaveOpenSystem=async()=>{'),mapping.indexOf('const confirmFolder=async()=>{'));
 assert.match(leave,/previous!==targetSystemId&&sessionState==='active'\?rootFor\(previous\):undefined/,'only a different, open, mapped system is left');
 assert.ok(leave.indexOf('await publishSystemWorkspace(previousRoot,previous,systems,users)')<leave.indexOf('await releaseLease(previousRoot,sessionId)'),'published before its lease is released');
 assert.match(leave,/FULL ACCESS SYSTEM SWITCH: local workspace published before leaving system \$\{name\}/);
 assert.match(leave,/READ-ONLY SESSION SWITCH: leaving system \$\{name\}/);
});

test('the open system is left only after the new folder is confirmed, so a refusal leaves it untouched',()=>{
 assert.match(mapping,/accepted=true;await leaveOpenSystem\(\)\};/);
 assert.match(mapping,/await confirmFolder\(\);mappedSystemId=current\.id;setSelected\(current\.id\)\}/,'a new, empty folder opens its system on screen too, as an existing folder already does');
 assert.match(mapping,/await confirmFolder\(\);mappedSystemId=stored\.id;[^}]*setSelected\(stored\.id\)/);
 const select=page.slice(page.indexOf('async function selectInformationSystem('),page.indexOf('async function selectInformationSystem(')+2000);
 assert.match(select,/FULL ACCESS SYSTEM SWITCH: local workspace published before leaving system/,'the same steps switching systems already takes');
});
