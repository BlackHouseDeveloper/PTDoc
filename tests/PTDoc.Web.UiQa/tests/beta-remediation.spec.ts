import { readFileSync } from 'node:fs';
import path from 'node:path';
import { expect, test } from '@playwright/test';
import { nextClinicWeekday, saveDraftAndWait } from './helpers/branch-live';

const script = (file: string) =>
  readFileSync(path.resolve(__dirname, '../../../src/PTDoc.UI/wwwroot/js', file), 'utf8');

test.use({ storageState: { cookies: [], origins: [] } });

test('The draft helper waits through Unsaved and Saving before allowing reload', async ({ page }) => {
  await page.setContent(`
    <button data-testid="footer-save">Save draft</button>
    <span data-testid="footer-state-label">Evaluation Note • Objective • Unsaved</span>
    <script>
      const footer = document.querySelector('span');
      document.querySelector('button').onclick = () => {
        setTimeout(() => footer.textContent = 'Evaluation Note • Objective • Saving…', 250);
        setTimeout(() => footer.textContent = 'Evaluation Note • Objective • Saved', 500);
      };
    </script>`);
  await saveDraftAndWait(page);
  expect(await page.getByTestId('footer-state-label').textContent()).toBe('Evaluation Note • Objective • Saved');
});

test('The appointment fixture skips closed weekends using the clinic calendar', () => {
  const now = new Date('2026-03-07T02:00:00Z');
  expect(nextClinicWeekday('America/Los_Angeles', now)).toEqual({ day: '2026-03-09', daysAhead: 3 });
  expect(nextClinicWeekday('UTC', now)).toEqual({ day: '2026-03-09', daysAhead: 2 });
  expect(nextClinicWeekday('UTC', new Date('2026-12-23T12:00:00Z'))).toEqual({ day: '2026-12-24', daysAhead: 1 });
});

test('Closing appointment details never restores the temporarily inert schedule', async ({ page }) => {
  await page.setContent(`
    <main data-modal-isolation-owner="blazor"><button id="open">Visit</button>
      <button id="filters">Filters</button></main>
    <aside><button>Outside</button></aside>
    <div class="appointment-detail-modal__overlay" hidden>
      <section id="details" role="dialog" aria-modal="true"><button id="close">Close</button></section>
    </div>`);
  await page.addScriptTag({ type: 'module', content: `${script('modal.js')}
    const schedule = document.querySelector('main');
    const overlay = document.querySelector('div');
    const dismiss = () => {
      // Blazor may render the background before the modal is disposed.
      schedule.inert = false;
      schedule.removeAttribute('aria-hidden');
      overlay.hidden = true;
      unregisterEscapeHandler('details');
    };
    document.querySelector('#close').onclick = dismiss;
    document.querySelector('#open').onclick = () => {
      schedule.inert = true;
      schedule.setAttribute('aria-hidden', 'true');
      overlay.hidden = false;
      registerEscapeHandler('details', { invokeMethodAsync: dismiss });
    };
    schedule.dataset.ready = 'true';` });
  await expect(page.locator('main')).toHaveAttribute('data-ready', 'true');
  for (let i = 0; i < 10; i++) {
    await page.locator('#open').click();
    await expect(page.locator('aside')).toHaveJSProperty('inert', true);
    if (i % 2) await page.keyboard.press('Escape');
    else await page.locator('#close').click();
    await expect(page.locator('main')).toHaveJSProperty('inert', false);
    await expect(page.locator('main')).not.toHaveAttribute('aria-hidden');
    await expect(page.locator('aside')).toHaveJSProperty('inert', false);
    await page.locator('#filters').click();
  }
});

test('A dialog consumes Escape before the mobile drawer restores toggle focus', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.setContent(`
    <button class="menu-toggle" aria-expanded="true">Menu</button>
    <div class="sidebar-backdrop"></div><button id="link">Patients</button>
    <section aria-modal="true" role="dialog"></section>`);
  await page.addScriptTag({ type: 'module', content: `${script('layout.js')}
    const toggle = document.querySelector('.menu-toggle');
    initializeMobileLayout({ invokeMethodAsync: async method => {
      if (method === 'DismissMobileMenuAsync') {
        toggle.setAttribute('aria-expanded', 'false');
        document.querySelector('.sidebar-backdrop').remove();
      }
    }});
    toggle.dataset.ready = 'true';` });
  const toggle = page.locator('.menu-toggle');
  await expect(toggle).toHaveAttribute('data-ready', 'true');
  await page.locator('#link').focus();
  await page.keyboard.press('Escape');
  await expect(toggle).toHaveAttribute('aria-expanded', 'true');
  await page.locator('section').evaluate(element => element.remove());
  await page.keyboard.press('Escape');
  await expect(toggle).toHaveAttribute('aria-expanded', 'false');
  await expect(toggle).toBeFocused();
});

test('PDF delivery recovers from a failed stream and downloads the returned bytes', async ({ page }) => {
  await page.setContent('<button>Export PDF</button>');
  await page.addScriptTag({ type: 'module', content: `${script('export-preview.js')}
    const button = document.querySelector('button');
    let attempt = 0;
    button.onclick = async () => {
      try {
        await downloadStreamFile('PTDoc-note.pdf', 'application/pdf', {
          arrayBuffer: async () => {
            if (!attempt++) throw new Error('Stream failed');
            return new TextEncoder().encode('%PDF-1.7\\n%%EOF').buffer;
          }
        });
      } catch { button.textContent = 'Retry'; }
    };
    button.dataset.ready = 'true';` });
  const button = page.getByRole('button');
  await expect(button).toHaveAttribute('data-ready', 'true');
  await button.click();
  await expect(button).toHaveText('Retry');
  const [download] = await Promise.all([page.waitForEvent('download'), button.click()]);
  expect(download.suggestedFilename()).toBe('PTDoc-note.pdf');
  expect(readFileSync(await download.path(), 'utf8')).toBe('%PDF-1.7\n%%EOF');
  await expect(page.locator('a[download]')).toHaveCount(0);
  await download.delete();
});
