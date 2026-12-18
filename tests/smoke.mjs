
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';

assert.equal(process.env.SMOKE_DISPOSABLE, '1', 'Use a separate test instance.');
const base = process.env.BASE_URL ?? 'http://127.0.0.1:5184';

async function request(path, method = 'GET', body, expected = 200, headers = {'X-Projects-Request':'1'}) {
  const response = await fetch(base + '/api' + path, {
    method, credentials:'omit', headers:{...headers,'Content-Type':'application/json'},
    body:body === undefined ? undefined : JSON.stringify(body), signal:AbortSignal.timeout(6000),
  });
  const result = await response.json().catch(()=>null);
  assert.equal(response.status, expected, JSON.stringify(result));
  assert.equal(response.headers.has('set-cookie'), false);
  return result;
}

const workspace = await request('/workspace');
assert.equal(workspace.user.id, 'local-workspace');
assert.equal(workspace.canWrite.length, 8);
await request('/auth/login','POST',{},404);
const project = {
  name:'Local smoke ' + randomUUID(), type:'Client', client:'Sample client', team:'Geometry',
  owner:'Project Owner', date:'2027-03-15', status:'Pending approval', health:'On track', scope:'Verify local access.',
};
await request('/records/projects','POST',project,403,{});
const draft = await request('/records/projects','POST',project,201);
const update = (module,row,changes) => request('/records/'+module+'/'+row.id,'PUT',{...row,...changes});
const active = await update('projects',draft,{status:'Active'});
const effort = await request('/records/time','POST',{
  name:'Smoke effort', projectId:active.id, owner:'Project Owner', date:'2027-03-10',
  hours:2, billable:'Yes', status:'Submitted',
},201);
const approved = await update('time',effort,{status:'Approved'});
assert.equal(approved.status,'Approved');
const billing = await request('/records/billing','POST',{
  name:'Smoke billing', projectId:active.id, timeId:approved.id, rate:500, date:'2027-03-10',status:'Draft',
},201);
assert.equal(billing.amount,1000);
const refreshed = await request('/workspace');
assert.ok(refreshed.data.projects.some(row=>row.id===active.id));
console.log('Verified direct workspace access, eight modules, protected writes, approvals, and INR billing without cookies.');

