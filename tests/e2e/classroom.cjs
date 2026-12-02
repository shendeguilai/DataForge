const assert = require('node:assert/strict');
const {randomBytes} = require('node:crypto');

// The student shares a generated canvas in this test. No desktop or webcam is accessed.
module.exports = async function classroomFlow({base, browser, page, api}) {
  const teacherContext = await browser.newContext();
  const studentContext = await browser.newContext();
  const errors = [];
  const teacher = await teacherContext.newPage(), student = await studentContext.newPage();
  for (const p of [teacher, student]) p.on('pageerror', error => errors.push(error.message));
  try {
    await teacherContext.request.post(base+'/api/auth/register',{data:{
      username:'classroom_teacher',password:'classroom-test-password',inviteCode:'443322'
    }}).then(r => assert.equal(r.status(),201));
    await page.goto(base+'/tools.html');
    await page.locator('#classroomLink').click();
    await page.getByRole('button',{name:'新建教室'}).click();
    await page.locator('#roomName').fill('一教室');
    await page.getByRole('button',{name:'创建教室'}).click();
    await page.locator('#roomTitle').getByText('一教室').waitFor();
    const seatCard = page.locator('.cr-seat').first();
    assert.equal(await page.locator('.cr-seat').count(),16);
    await page.locator('#roomAdmin summary').click();
    await page.locator('#teacherName').fill('classroom_teacher');
    await page.getByRole('button',{name:'添加教师'}).click();
    await page.locator('#teachers li').filter({hasText:'classroom_teacher'}).waitFor();
    await seatCard.getByRole('button',{name:'设备管理'}).click();
    await page.getByRole('button',{name:'生成配对码'}).click();
    await page.locator('#pairResult').waitFor();
    const code = (await page.locator('#pairResult').textContent()).slice(0,16);
    await page.locator('#deviceDialog').getByRole('button',{name:'关闭'}).click();
    const deviceKey = randomBytes(32).toString('base64url');
    const paired = await studentContext.request.post(base+'/api/classroom/device/pair',{data:{code,key:deviceKey}});
    assert.equal(paired.status(),200);
    const heartbeat = async () => {
      const r = await studentContext.request.post(base+'/api/classroom/device/heartbeat',{
        headers:{Authorization:'Bearer '+deviceKey},data:{version:'test',desktop:'synthetic-desktop'}
      });
      assert.equal(r.status(),200);
      return r.json();
    };
    await heartbeat();
    await teacher.goto(base+'/tools.html');
    await teacher.locator('#classroomLink').click();
    await teacher.locator('#inviteRoom').click();
    await teacher.locator('#message').getByText(/已向 1 台/).waitFor();
    const {offer} = await heartbeat();
    assert.ok(offer.ticket);
    await student.addInitScript(() => {
      window.captureRequests = 0;
      navigator.mediaDevices.getDisplayMedia = async () => {
        window.captureRequests++;
        const canvas = document.createElement('canvas');
        canvas.width=320; canvas.height=200;
        const ctx = canvas.getContext('2d');
        const stream = canvas.captureStream(5);
        const draw = () => {ctx.fillStyle='#387298';ctx.fillRect(0,0,320,200);};
        draw();
        const timer = setInterval(draw,100);
        window.addEventListener('pagehide',()=>clearInterval(timer),{once:true});
        return stream;
      };
    });
    await student.goto(base+'/classroom-share.html#'+offer.ticket);
    await student.locator('#accept').waitFor();
    assert.equal(await student.evaluate(()=>window.captureRequests),0);
    assert.equal(new URL(student.url()).hash,'');
    await student.locator('#accept').click();
    await student.locator('#stop').waitFor();
    const thumbnail = teacher.locator('.cr-seat').first().locator('img');
    await thumbnail.waitFor({state:'visible',timeout:18000});
    assert.ok(await thumbnail.evaluate(img=>img.naturalWidth>0));
    assert.equal(await student.evaluate(()=>window.captureRequests),1);
    const dashboard = await api(page,'/api/classroom/rooms');
    const detail = await api(page,'/api/classroom/rooms/'+dashboard.rooms[0].id);
    const frame = base+'/api/classroom/seats/'+detail.seats[0].id+'/frame?visit='+offer.id;
    assert.equal((await teacherContext.request.get(frame)).status(),200);
    assert.equal((await studentContext.request.get(frame)).status(),401);
    await page.locator('#teachers li button').click();
    await page.waitForFunction(()=>!document.querySelector('#teachers li'));
    assert.equal((await teacherContext.request.get(frame)).status(),403);
    await thumbnail.waitFor({state:'hidden',timeout:10000});
    await student.locator('#stop').waitFor({state:'hidden',timeout:20000});
    assert.equal(await student.locator('#preview').evaluate(video=>video.srcObject),null);
    await page.locator('#showHistory').click();
    await page.locator('#history').getByText(/授权已撤销/).waitFor();
    await page.setViewportSize({width:390,height:844});
    assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth <= innerWidth+2));
    await page.setViewportSize({width:1365,height:900});
    assert.deepEqual(errors,[]);
    console.log('PASS classroom UI, explicit local consent, fresh image, access revocation, audit and mobile layout');
  } finally {
    await teacherContext.close(); await studentContext.close();
  }
};
