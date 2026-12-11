const assert = require('node:assert/strict');
const { createHmac } = require('node:crypto');
const { chromium } = require(process.env.CSP_PLAYWRIGHT_PATH);
const base = new URL(process.env.CSP_TEST_URL);
assert.equal(base.hostname, '127.0.0.1', 'Only the loopback fixture is allowed');
assert.equal(base.protocol, 'http:');
const turnstileUrl = 'https://challenges.cloudflare.com/turnstile/v0/api.js';
const fixtureFrame = 'https://challenges.cloudflare.com/csp-isolated-frame';
let vendorScript = 0;
let vendorFrame = 0;
const browserErrors = [];
const policyEvents = [];

// RFC 6238 authenticator for the disposable account's locally generated key.
function fixtureTotp(secret) {
  assert.match(secret, /^[A-Z2-7]+$/i);
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
  const key = [];
  let remaining = 0;
  let bits = 0;
  for (const char of secret.toUpperCase()) {
    bits = (bits << 5) | alphabet.indexOf(char);
    remaining += 5;
    if (remaining >= 8) {
      remaining -= 8;
      key.push((bits >>> remaining) & 255);
    }
  }
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30000)));
  const hash = createHmac('sha1', Buffer.from(key)).update(counter).digest();
  return String((hash.readUInt32BE(hash[hash.length - 1] & 15) & 0x7fffffff) % 1000000).padStart(6, '0');
}

async function checkPolicy(page, route, allowTurnstile = false) {
  const response = await page.goto(new URL(route, base).href);
  assert.equal(response.status(), 200, route);
  const headers = response.headers();
  assert.match(headers['cache-control'], /no-store/);
  const policy = headers['content-security-policy'];
  const directives = Object.fromEntries(policy.split(';').map(item => {
    const [key, ...values] = item.trim().split(/\s+/);
    return [key, values];
  }));
  assert(!directives['script-src'].includes("'unsafe-inline'"));
  assert.deepEqual(directives['script-src-attr'], ["'none'"]);
  assert.deepEqual(directives['frame-ancestors'], ["'none'"]);
  assert.deepEqual(directives['object-src'], ["'none'"]);
  assert.equal(directives['script-src'].includes('https://challenges.cloudflare.com'), allowTurnstile);
  assert.deepEqual(directives['frame-src'], [allowTurnstile ? 'https://challenges.cloudflare.com' : "'none'"]);
  const nonce = directives['script-src'].map(source => /^'nonce-(.+)'$/.exec(source)?.[1]).find(Boolean);
  assert(nonce && Buffer.from(nonce, 'base64').length === 24);
  const scriptNonces = await page.locator('script:not([src])').evaluateAll(scripts => scripts.map(script => script.nonce));
  assert(scriptNonces.every(value => value === nonce), 'Trusted inline scripts match the header');
  return nonce;
}

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.CSP_BROWSER_EXE, headless: true,
    args: ['--disable-background-networking'] });
  try {
    const context = await browser.newContext();
    await context.exposeBinding('fixturePolicyEvent', (_source, event) => policyEvents.push(event));
    await context.addInitScript(() => document.addEventListener('securitypolicyviolation', event => {
      void window.fixturePolicyEvent({ directive: event.effectiveDirective, blocked: event.blockedURI });
    }));
    // Never contact a real CAPTCHA, analytics service, or production site. The
    // browser still enforces its CSP on these exact script and frame origins.
    await context.route('**/*', async route => {
      const request = route.request();
      const url = new URL(request.url());
      if (url.origin === base.origin) {
        return route.continue({ headers: { ...request.headers(), 'x-forwarded-proto': 'https' } });
      }
      if (url.href === turnstileUrl) {
        vendorScript++;
        return route.fulfill({ contentType: 'application/javascript', body:
          "document.querySelector('.cf-turnstile').appendChild(Object.assign(document.createElement('iframe'),{src:'https://challenges.cloudflare.com/csp-isolated-frame',title:'Local Turnstile fixture'}));" });
      }
      if (url.href === fixtureFrame) {
        vendorFrame++;
        return route.fulfill({ contentType: 'text/html', body: '<p>Offline Turnstile frame</p>' });
      }
      return route.abort();
    });
    const page = await context.newPage();
    page.setDefaultTimeout(9000);
    page.on('pageerror', error => browserErrors.push(error.message));

    const homeNonce = await checkPolicy(page, '/');
    await page.locator('[data-search-toggle="open"]:visible').first().click();
    assert(await page.locator('#searchOverlay').isVisible());
    await page.locator('[data-search-toggle="close"]').click();
    assert(!(await page.locator('#searchOverlay').isVisible()));
    assert.notEqual(await checkPolicy(page, '/'), homeNonce);

    const hireNonce = await checkPolicy(page, '/hire', true);
    assert.equal(await page.locator('script[src*="turnstile"]').evaluate(script => script.nonce), hireNonce);
    await page.frameLocator('iframe[title="Local Turnstile fixture"]').getByText('Offline Turnstile frame').waitFor();
    assert(vendorScript >= 1 && vendorFrame >= 1, 'Provider script and frame are both allowed by the browser');
    await page.locator('[data-hire-action="track-open"]').click();
    assert(await page.locator('#trackModal').isVisible());
    await page.locator('[data-hire-action="track-close"]').first().click();
    assert(!(await page.locator('#trackModal').isVisible()));
    await page.locator('#contactName').fill('Synthetic tester');
    await page.locator('#contactEmail').fill('tester@example.invalid');
    await page.locator('#contactMessage').fill('No external service should be called for this fixture.');
    await page.locator('#contactForm button[type=submit]').click();
    await page.getByText('The anti-spam verification could not be completed. Please try again.').waitFor();
    console.log('PASS: public controls, per-response nonce, Turnstile script/frame allowance and absent-proof rejection.');

    await checkPolicy(page, '/rehearsal-panel/account/login');
    await page.locator('#Email').fill('admin@example.invalid');
    await page.locator('#Password').fill(process.env.CSP_TEST_ADMIN_PASSWORD);
    await page.locator('button[type=submit]').click();
    await page.locator('#adminSidebar').waitFor({ state: 'attached' });
    await checkPolicy(page, '/rehearsal-panel');
    await checkPolicy(page, '/rehearsal-panel/accountsecurity');
    console.log('PASS: restricted CSP and successful local admin sign-in and security settings.');

    await checkPolicy(page, '/rehearsal-panel/page');
    let dialogSeen = false;
    page.once('dialog', async dialog => {
      dialogSeen = true;
      await dialog.dismiss();
    });
    const form = page.locator('form[data-confirm-submit]').first();
    await form.locator('button[type=submit]').click();
    assert(dialogSeen, 'Destructive confirmation still runs');
    assert.equal(new URL(page.url()).pathname.toLowerCase(), '/rehearsal-panel/page');

    await checkPolicy(page, '/rehearsal-panel/team/create');
    await page.locator('.EasyMDEContainer').waitFor();
    await page.locator('[data-add-member]').click();
    await page.locator('[data-member-field=Name]').fill('Synthetic member');
    await page.locator('[data-add-member]').click();
    assert.equal(await page.locator('[data-member-field=Name]').first().inputValue(), 'Synthetic member');
    await page.locator('[data-remove-member]').last().click();
    assert.equal(await page.locator('[data-member-field=Name]').count(), 1);

    await checkPolicy(page, '/rehearsal-panel/homelab/edit/81002');
    await page.locator('[data-topology-action=add-device]').click();
    await page.locator('[data-topology-action=add-device]').click();
    assert.equal(await page.locator('[data-topology-card=device]').count(), 2);
    await page.locator('[data-device-field=label]').first().fill('Synthetic device');
    await page.locator('[data-device-field=deviceType]').first().selectOption('switch');
    await page.locator('[data-topology-action=add-connection]').click();
    await page.locator('[data-connection-field=label]').fill('Synthetic link');
    await page.locator('[data-connection-action=remove]').click();
    assert.equal(await page.locator('[data-topology-card=connection]').count(), 0);
    assert.equal(await page.locator('[data-device-field=label]').first().inputValue(), 'Synthetic device');

    await checkPolicy(page, '/rehearsal-panel/accountsecurity');
    await page.locator('#setupCurrentPassword').fill(process.env.CSP_TEST_ADMIN_PASSWORD);
    await page.getByRole('button', { name: 'Show authenticator setup' }).click();
    const setup = page.locator('dd').filter({ hasText: 'otpauth://' });
    await setup.waitFor();
    const secret = new URL((await setup.textContent()).trim()).searchParams.get('secret');
    await page.locator('#enableCurrentPassword').fill(process.env.CSP_TEST_ADMIN_PASSWORD);
    await page.locator('#AuthenticatorCode').fill(fixtureTotp(secret));
    await page.getByRole('button', { name: 'Enable two-factor authentication' }).click();
    await page.getByRole('heading', { name: 'Store your recovery codes now' }).waitFor();
    assert.equal(await page.getByRole('region', { name: 'Recovery codes' }).locator('code').count(), 10);
    await context.clearCookies();

    await checkPolicy(page, '/rehearsal-panel/account/login');
    await page.locator('#Email').fill('admin@example.invalid');
    await page.locator('#Password').fill(process.env.CSP_TEST_ADMIN_PASSWORD);
    await page.locator('button[type=submit]').click();
    await page.waitForURL(/\/account\/loginwithtwofactor/i);
    const challenge = new URL(page.url());
    await checkPolicy(page, challenge.pathname + challenge.search);
    await page.locator('#Code').fill(fixtureTotp(secret));
    await page.getByRole('button', { name: 'Verify and sign in' }).click();
    await page.locator('#adminSidebar').waitFor({ state: 'attached' });
    console.log('PASS: authenticator enrollment and real two-factor challenge for the disposable admin.');

    assert.deepEqual(policyEvents, [], 'No CSP violations in covered normal workflows');
    assert.deepEqual(browserErrors, [], 'No script errors in covered normal workflows');
    console.log('PASS: editor, confirmation, dynamic team controls and Homelab topology work without inline event attributes.');
  } finally {
    await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
