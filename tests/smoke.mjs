
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';

assert.equal(process.env.SMOKE_DISPOSABLE, '1', 'Use a separate test instance.');
const base = process.env.BASE_URL ?? 'http://127.0.0.1:5184';
const email = process.env.SMOKE_ADMIN_EMAIL;
const password = process.env.SMOKE_ADMIN_PASSWORD;
assert.ok(email && password, 'Provide credentials for the isolated SQL test account.');
let session = '';

async function request(path, method = 'GET', body, expected = 200, headers = {'X-Projects-Request':'1'}) {
  const response = await fetch(base + '/api' + path, {
    method, credentials:'omit', headers:{...headers,'Content-Type':'application/json', ...(session ? { Cookie:session } : {})},
    body:body === undefined ? undefined : JSON.stringify(body), signal:AbortSignal.timeout(6000),
  });
  const result = await response.json().catch(()=>null);
  assert.equal(response.status, expected, JSON.stringify(result));
  if (path === '/auth/login' && expected === 204) {
    const cookie = response.headers.get('set-cookie');
    assert.match(cookie ?? '', /HttpOnly/i);
    assert.match(cookie ?? '', /SameSite=Strict/i);
    session = cookie.split(';', 1)[0];
  }
  return result;
}

await request('/workspace','GET',undefined,401);
assert.deepEqual(await request('/auth/providers'), {microsoft:null});
await request('/roles','GET',undefined,401);
await request('/auth/login','POST',{email,password:'invalid-test-password'},401);
await request('/auth/login','POST',{email,password},403,{});
await request('/auth/login','POST',{email,password},204);
const workspace = await request('/workspace');
assert.equal(workspace.user.id, 'local-workspace');
assert.equal(workspace.user.email, email);
assert.equal(workspace.canWrite.length, 8);
assert.ok(!JSON.stringify(workspace).includes('PasswordHash'));
const policies = await request('/roles');
assert.deepEqual(policies.map(policy=>policy.role), ['Administrator','ProjectManager','ProjectLead','Member','Finance']);
const managerPolicy = policies.find(policy=>policy.role==='ProjectManager');
assert.ok(managerPolicy.canApprove.includes('projects'));
assert.deepEqual(policies.find(policy=>policy.role==='Finance').canWrite, ['costs','billing']);
const adminPolicy = policies.find(policy=>policy.role==='Administrator');
assert.equal(adminPolicy.editable,true);
const project = {
  name:'Local smoke ' + randomUUID(), type:'Client', client:'Sample client', team:'Geometry',
  owner:'Project Owner', startDate:'2027-03-01', estimatedEndDate:'2027-03-15',
  status:'Pending approval', health:'On track', scope:'Verify local access.',
};
await request('/records/projects','POST',project,403,{});
const adminPolicyPath = '/roles/Administrator/permissions';
const restrictedAdmin = await request(adminPolicyPath,'PUT',{
  revision: adminPolicy.revision,
  permissions: {...adminPolicy.permissions, projects:{view:false,create:false,edit:false,approve:false}},
});
assert.ok(!restrictedAdmin.canRead.includes('projects'));
const restrictedWorkspace = await request('/workspace');
assert.ok(!restrictedWorkspace.canRead.includes('projects'));
assert.ok(restrictedWorkspace.canRead.includes('billing'));
await request('/records/projects','POST',project,403);
assert.ok((await request('/roles')).some(policy=>policy.role==='Administrator'));
const adminModuleAccessPath = '/users/local-workspace/module-access';
const adminModuleAccess = await request(adminModuleAccessPath);
const savedAdminModuleAccess = await request(adminModuleAccessPath,'PUT',{
  revision:adminModuleAccess.revision,grants:{projects:'view'},
});
const adminWithExtraAccess = await request('/workspace');
assert.equal(adminWithExtraAccess.user.role,'Administrator');
assert.ok(adminWithExtraAccess.canRead.includes('projects'));
assert.ok(!adminWithExtraAccess.canCreate.includes('projects'));
assert.equal((await request('/roles')).find(policy=>policy.role==='Administrator').permissions.projects.view,false);
await request(adminModuleAccessPath,'PUT',{revision:savedAdminModuleAccess.revision,grants:{}});
assert.ok(!(await request('/workspace')).canRead.includes('projects'));
await request(adminPolicyPath,'PUT',{revision:restrictedAdmin.revision,permissions:adminPolicy.permissions});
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
const member = {
  name: 'Smoke member ' + randomUUID(),
  email: randomUUID() + '@smoke.amnikon.local',
  password: randomUUID(),
  team: 'Geometry',
  role: 'Member',
};
const account = await request('/users','POST',member,201);
assert.equal(account.role, 'Member');
assert.equal(account.email, member.email);
assert.ok(!('passwordHash' in account));
await request('/users','POST',member,409);
assert.ok((await request('/users')).some(user=>user.id===account.id));
const rolePath = '/users/'+account.id+'/role';
const moduleAccessPath = '/users/'+account.id+'/module-access';
const rootRolePath = '/users/local-workspace/role';
await request(rootRolePath,'PUT',{role:'Member',previousRole:'Administrator',team:'Amnikon'},409);
await request('/records/projects','POST',{
  name:'Internal-only smoke project', type:'Internal', team:'Amnikon',
  owner:'Test lead', startDate:'2027-03-01', estimatedEndDate:'2027-03-15', status:'Draft', health:'On track',
},201);
const task = await request('/records/tasks','POST',{
  name:'Assigned smoke task', projectId:active.id, owner:member.name, ownerUserId:account.id,
  date:'2027-03-12', status:'To do', priority:'Normal',
},201);
await request('/auth/logout','POST',undefined,204);
session = '';
await request('/workspace','GET',undefined,401);
await request('/auth/login','POST',{email:member.email,password:member.password},204);
const memberWorkspace = await request('/workspace');
assert.equal(memberWorkspace.user.id, account.id);
assert.deepEqual(memberWorkspace.data.projects.map(project=>project.id), [active.id]);
assert.ok(!memberWorkspace.canRead.includes('billing'));
assert.ok(memberWorkspace.data.billing.length===0);
await request('/users','GET',undefined,403);
await request(rolePath,'PUT',{role:'Administrator',previousRole:'Member'},403);
await request('/roles','GET',undefined,403);
await request(adminPolicyPath,'PUT',{revision:0,permissions:adminPolicy.permissions},403);
await request(adminModuleAccessPath,'GET',undefined,403);
await request(adminModuleAccessPath,'PUT',{revision:0,grants:{projects:'manage'}},403);
await request(rolePath,'PUT',{role:'Finance',previousRole:'Member'},403);
await request('/users','POST',{...member,email:randomUUID()+'@smoke.amnikon.local'},403);
await request('/records/projects','POST',project,403);
assert.equal((await update('tasks',task,{status:'In progress'})).status,'In progress');
const memberSession = session;
await request('/auth/login','POST',{email,password},204);
const adminSession = session;
assert.deepEqual(await request(moduleAccessPath), {revision:0, grants:{}});
await request(moduleAccessPath,'PUT',{revision:0,grants:{billing:'owner'}},400);
await request(moduleAccessPath,'PUT',{revision:0,grants:{billing:'view'}});
session = memberSession;
const viewBilling = await request('/workspace');
assert.equal(viewBilling.user.role,'Member');
assert.deepEqual(viewBilling.canRead, [...memberWorkspace.canRead,'billing']);
assert.deepEqual(viewBilling.data.billing.map(row=>row.id), [billing.id]);
assert.ok(!viewBilling.canWrite.includes('billing'));
assert.deepEqual(viewBilling.billingTimeOptions, []);
await request(moduleAccessPath,'PUT',{revision:1,grants:{billing:'manage'}},403);
await request('/records/billing/'+billing.id,'PUT',{...billing,rate:650},403);
session = adminSession;
await request(moduleAccessPath,'PUT',{revision:0,grants:{billing:'manage'}},409);
await request(moduleAccessPath,'PUT',{revision:1,grants:{billing:'manage'}});
session = memberSession;
const manageBilling = await request('/workspace');
assert.ok(manageBilling.canCreate.includes('billing'));
assert.ok(manageBilling.canWrite.includes('billing'));
assert.ok(!manageBilling.data.time.some(row=>row.id===approved.id));
assert.deepEqual(manageBilling.billingTimeOptions, [{id:approved.id,projectId:active.id,name:approved.name}]);
assert.equal((await update('billing',billing,{rate:650})).amount,1300);
await request('/records/billing','POST',{...billing,projectId:'missing-project'},404);
session = adminSession;
await request(moduleAccessPath,'PUT',{revision:2,grants:{}});
session = memberSession;
assert.ok(!(await request('/workspace')).canRead.includes('billing'));
await request('/records/billing/'+billing.id,'PUT',{...billing,rate:700},403);
session = adminSession;
const promoted = await request(rolePath,'PUT',{role:'Finance',previousRole:'Member'});
assert.equal(promoted.role,'Finance');
assert.equal(promoted.team,member.team);
await request(rolePath,'PUT',{role:'ProjectLead',previousRole:'Member'},409);
session = memberSession;
const changedWorkspace = await request('/workspace');
assert.equal(changedWorkspace.user.role,'Finance');
assert.deepEqual(changedWorkspace.canWrite,['costs','billing']);
session = adminSession;
const manager = {...member, name:'Smoke manager '+randomUUID(), email:randomUUID()+'@smoke.amnikon.local', role:'ProjectManager'};
const managerAccount = await request('/users','POST',manager,201);
assert.equal(managerAccount.role,'ProjectManager');
const managerProject = await request('/records/projects','POST',{...project,name:'Manager approval '+randomUUID()},201);
const pendingProject = await request('/records/projects','POST',{...project,name:'Restricted approval '+randomUUID()},201);
const outsideProject = await request('/records/projects','POST',{...project,team:'Ravid IT',name:'Other team '+randomUUID()},201);
await request('/auth/login','POST',{email:manager.email,password:manager.password},204);
const managerSession = session;
const policyPath = '/roles/ProjectManager/permissions';
await request(policyPath,'PUT',{revision:0,permissions:managerPolicy.permissions},403);
await request('/records/projects/'+outsideProject.id,'PUT',{...outsideProject,status:'Active'},404);
assert.equal((await update('projects',managerProject,{status:'Active'})).status,'Active');
session = adminSession;
const reduced = {...managerPolicy.permissions,projects:{...managerPolicy.permissions.projects,approve:false}};
const savedPolicy = await request(policyPath,'PUT',{revision:0,permissions:reduced});
assert.equal(savedPolicy.permissions.projects.approve,false);
await request(policyPath,'PUT',{revision:0,permissions:reduced},409);
await request(policyPath,'PUT',{revision:savedPolicy.revision,
  permissions:{...reduced,billing:{...reduced.billing,edit:true}}},400);
session = managerSession;
await request('/records/projects/'+pendingProject.id,'PUT',{...pendingProject,status:'Active'},403);
assert.ok(!(await request('/workspace')).canApprove.includes('projects'));
session = adminSession;
const newAdmin = await request(rolePath,'PUT',{role:'Administrator',previousRole:'Finance'});
assert.equal(newAdmin.role,'Administrator');
assert.equal(newAdmin.team,member.team);
session = memberSession;
assert.equal((await request('/workspace')).user.role,'Administrator');
assert.ok((await request('/users')).some(user=>user.id==='local-workspace'));
await request(rootRolePath,'PUT',{role:'Member',previousRole:'Administrator'},400);
const formerAdmin = await request(rootRolePath,'PUT',{role:'Member',previousRole:'Administrator',team:'Amnikon'});
assert.equal(formerAdmin.team,'Amnikon');
await request(rolePath,'PUT',{role:'Finance',previousRole:'Administrator'},409);
session = adminSession;
assert.equal((await request('/workspace')).user.role,'Member');
await request('/users','GET',undefined,403);
session = memberSession;
await request(rootRolePath,'PUT',{role:'Administrator',previousRole:'Member'});
const createdAdmin = await request('/users','POST',{
  ...member, name:'Additional smoke admin', email:randomUUID()+'@smoke.amnikon.local', role:'Administrator',
},201);
assert.equal(createdAdmin.role,'Administrator');
await request('/auth/logout','POST',undefined,204);
const crossTeam = {...member, name:'Cross-team member', email:randomUUID()+'@smoke.amnikon.local', team:'Ravid IT'};
const crossAccount = await request('/users','POST',crossTeam,201);
await request('/records/projects','POST',{...project, startDate:undefined},400);
await request('/records/projects','POST',{...project, startDate:'2027-03-16'},400);
await request('/records/projects','POST',{...project, memberIds:['unknown-account']},400);
const mixed = await request('/records/projects','POST',{
  ...project, name:'Mixed-team project', ownerUserId:managerAccount.id,
  memberIds:[crossAccount.id,account.id,account.id,managerAccount.id],
},201);
assert.equal(mixed.owner,managerAccount.name);
assert.deepEqual(mixed.memberIds,[crossAccount.id,account.id]);
assert.equal(mixed.startDate,project.startDate);
assert.equal(mixed.estimatedEndDate,project.estimatedEndDate);
await request('/auth/login','POST',{email:crossTeam.email,password:crossTeam.password},204);
const crossWorkspace = await request('/workspace');
assert.ok(crossWorkspace.data.projects.some(row=>row.id===mixed.id));
assert.ok(!crossWorkspace.data.projects.some(row=>row.id===active.id));
assert.ok(!crossWorkspace.projectPeople.some(person=>'email' in person));
session = adminSession;
const assignedTask = await request('/records/tasks','POST',{
  name:'Cross-team task', projectId:mixed.id, owner:crossAccount.name, ownerUserId:crossAccount.id,
  date:'2027-03-12', status:'To do', priority:'Normal',
},201);
await request('/auth/login','POST',{email:crossTeam.email,password:crossTeam.password},204);
assert.equal((await update('tasks',assignedTask,{status:'In progress'})).status,'In progress');
session = adminSession;
await update('projects',mixed,{memberIds:[account.id]});
await request('/auth/login','POST',{email:crossTeam.email,password:crossTeam.password},204);
assert.ok(!(await request('/workspace')).data.projects.some(row=>row.id===mixed.id));
console.log('Verified cross-team project membership, project dates, user permissions, team isolation, and INR billing.');

