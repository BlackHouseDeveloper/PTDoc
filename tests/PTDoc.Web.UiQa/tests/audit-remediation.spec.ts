import { Browser, expect, Page, test } from '@playwright/test';
import {
  attachConsoleCapture,
  authenticateIfNeeded,
  expectNoRelevantConsoleErrors,
  waitForAppInteractive
} from './helpers/auth';

const webBaseUrl = process.env.PTDOC_WEB_BASE_URL ?? 'http://localhost:5145';
const intakePath = process.env.PTDOC_UI_QA_INTAKE_PATH;
const writableNoteWorkspacePath = process.env.PTDOC_UI_QA_WRITABLE_NOTE_WORKSPACE_PATH;
const evaluationDraftPath = process.env.PTDOC_UI_QA_EVALUATION_DRAFT_PATH;
const patientChartPath = process.env.PTDOC_UI_QA_PATIENT_CHART_PATH
  ?? '/patient/f9c2cb68-4ab4-4f57-a1db-73ed8e2da789';
const ptUsername = process.env.PTDOC_UI_QA_PT_USERNAME ?? 'amorgan';
const ptPin = process.env.PTDOC_UI_QA_PT_PIN ?? process.env.PTDOC_UI_QA_PIN;
const ptaUsername = process.env.PTDOC_UI_QA_PTA_USERNAME;
const ptaPin = process.env.PTDOC_UI_QA_PTA_PIN ?? process.env.PTDOC_UI_QA_PIN;
const requireFullFixtures = process.env.PTDOC_UI_QA_REQUIRE_FULL_FIXTURES === 'true';

test.describe('PTDoc audit remediation QA', () => {
  test('public policy pages render anonymously', async ({ page }) => {
    await page.context().clearCookies();

    await gotoInteractive(page, '/sms-consent');
    await expect(page.getByRole('heading', { name: /PTDoc SMS Consent and Text Messaging Terms/i })).toBeVisible();

    await gotoInteractive(page, '/privacy');
    await expect(page.getByRole('heading', { name: /PTDoc Privacy Policy/i })).toBeVisible();

    await gotoInteractive(page, '/terms');
    await expect(page.getByRole('heading', { name: /PTDoc Terms and Conditions/i })).toBeVisible();
  });

  test('login validation and protected dashboard route behave consistently', async ({ page, browser }) => {
    await page.context().clearCookies();
    await gotoInteractive(page, '/login');

    const loginSubmit = page.locator('form[data-testid="login-form"] button[type="submit"]');
    await loginSubmit.click();
    await expect(page.getByText('Username or email is required.')).toBeVisible();
    await expect(page.getByText('PIN is required.')).toBeVisible();

    await page.locator('#username').fill('testuser');
    await page.locator('#pin').fill('12');
    await loginSubmit.click();
    await expect(page.getByText('PIN must be 4 digits or 8 to 12 digits.')).toBeVisible();

    await expectProtectedRoutesRequireLogin(browser, ['/dashboard', '/appointments', '/notes', '/audit-missing-route']);

    await authenticateIfNeeded(page);
    await gotoInteractive(page, '/dashboard');
    await expect(page.locator('body')).toContainText(/Dashboard/i);

    await gotoInteractive(page, '/logout');
    await expect(page.locator('#username')).toBeVisible();
    for (const route of ['/dashboard', '/appointments', '/notes', '/audit-missing-route']) {
      await gotoProtectedRouteExpectingLogin(page, route);
      await expect(page.locator('#username')).toBeVisible();
    }
    await expectNoRelevantConsoleErrors(page);
  });

  test('dashboard notes-due card opens the actionable appointments queue', async ({ page }) => {
    await authenticateIfNeeded(page);
    await gotoInteractive(page, '/');

    await page.getByRole('button', { name: 'Open appointments needing notes today' }).click();
    await expect(page).toHaveURL(/\/appointments\?needsNote=true&dateRange=today$/);
    await waitForAppInteractive(page);
    await expect(page.locator('body')).toContainText(/Appointments/i);
    await expectNoRelevantConsoleErrors(page);
  });

  test('menu toggle activates with Enter and Space at desktop and mobile widths', async ({ page }) => {
    await authenticateIfNeeded(page);

    for (const viewport of [
      { width: 1440, height: 900 },
      { width: 390, height: 844 },
    ]) {
      await page.setViewportSize(viewport);
      await gotoInteractive(page, '/dashboard');

      const menuToggle = page.locator('button.menu-toggle');
      await expect(menuToggle).toBeVisible();
      const expectedInitialState = viewport.width < 1200 ? 'false' : 'true';
      await expect(menuToggle).toHaveAttribute('aria-expanded', expectedInitialState);
      if (expectedInitialState === 'true') {
        await menuToggle.click();
        await expect(menuToggle).toHaveAttribute('aria-expanded', 'false');
      }

      await expect(menuToggle).toHaveAttribute('aria-label', 'Open menu');
      await menuToggle.focus();
      await page.keyboard.press('Enter');
      await expect(menuToggle).toHaveAttribute('aria-expanded', 'true');

      if (viewport.width < 1200) {
        await page.keyboard.press('Escape');
        await expect(menuToggle).toHaveAttribute('aria-expanded', 'false');
        await expect(menuToggle).toBeFocused();
        await page.keyboard.press('Space');
        await expect(menuToggle).toHaveAttribute('aria-expanded', 'true');
      }
      await menuToggle.focus();
      await page.keyboard.press('Space');
      await expect(menuToggle).toHaveAttribute('aria-expanded', 'false');
    }

    await expectNoRelevantConsoleErrors(page);
  });

  test('appointments week view defaults to clinician grouping and can switch to day grouping', async ({ page }) => {
    await authenticateIfNeeded(page);
    await gotoInteractive(page, '/appointments');

    const weekView = page.getByRole('link', { name: 'Week View' });
    await expect(weekView).toHaveAttribute('href', '/appointments?dateRange=week');
    await gotoInteractive(page, '/appointments?dateRange=week');

    await expect(page.locator('.week-grouping-control')).toBeVisible();
    await expect(page.locator('[data-testid="appointments-week-clinician-selector"]')).toBeVisible();
    await expect(page.locator('#appointments-week-clinician-select')).toBeVisible();
    await expect(page.locator('body')).toContainText(/Week Schedule|Week of/i);

    const clinicianGrid = page.locator('.scheduler-grid.week-grouping-clinician');
    await Promise.any([
      expect(clinicianGrid).toBeVisible(),
      expect(page.locator('body')).toContainText(/No appointments scheduled for this week|No appointments need notes for this period/i),
    ]);

    await page.getByRole('button', { name: 'Day' }).click();
    const dayGrid = page.locator('.scheduler-grid.week-grouping-day');
    await Promise.any([
      expect(dayGrid).toBeVisible(),
      expect(page.getByRole('button', { name: 'Day' })).toHaveAttribute('aria-pressed', 'true'),
    ]);
    await expectNoRelevantConsoleErrors(page);
  });

  test('patients add action opens modal without relying on hydrated click only', async ({ page }) => {
    await authenticateIfNeeded(page);
    await gotoInteractive(page, '/patients');
    await expect(page.locator('.patient-card-action').first()).toContainText('Open chart');

    const addPatient = page.getByRole('link', { name: /^Add Patient$/ });
    await expect(addPatient).toHaveAttribute('href', '/patients?action=add');
    await gotoInteractive(page, '/patients?action=add');

    await expect(page).toHaveURL(/\/patients\?action=add$/);
    await expect(page.getByRole('heading', { name: 'Add New Patient' })).toBeVisible();
    await expect(page.locator('#firstName')).toBeVisible();

    await page.locator('#firstName').fill('Focus');
    await page.locator('#lastName').focus();
    await page.waitForTimeout(100);
    await expect(page.locator('#lastName')).toBeFocused();
    await expectNoRelevantConsoleErrors(page);
  });

  test('dark-mode disabled Send Intake action retains WCAG AA contrast', async ({ page }) => {
    await authenticateIfNeeded(page);
    await gotoInteractive(page, '/patients');
    await setTheme(page, 'dark');

    await page.getByRole('button', { name: 'Send Intake', exact: true }).first().click();
    const dialog = page.getByRole('dialog', { name: 'Send Intake Form' });
    await expect(dialog).toBeVisible();
    const disabledSend = dialog.getByRole('button', { name: 'Send Invite', exact: true });
    await expect(disabledSend).toBeDisabled();

    const contrast = await disabledSend.evaluate(element => {
      const style = window.getComputedStyle(element);
      const luminance = (cssColor: string) => {
        const channels = cssColor.match(/[\d.]+/g)?.slice(0, 3).map(Number) ?? [];
        const linear = channels.map(channel => {
          const normalized = channel / 255;
          return normalized <= 0.04045
            ? normalized / 12.92
            : Math.pow((normalized + 0.055) / 1.055, 2.4);
        });
        return (0.2126 * linear[0]) + (0.7152 * linear[1]) + (0.0722 * linear[2]);
      };
      const ratio = (first: string, second: string) => {
        const firstLuminance = luminance(first);
        const secondLuminance = luminance(second);
        return (Math.max(firstLuminance, secondLuminance) + 0.05)
          / (Math.min(firstLuminance, secondLuminance) + 0.05);
      };

      return {
        text: ratio(style.color, style.backgroundColor),
        boundary: ratio(style.borderTopColor, style.backgroundColor),
      };
    });

    expect(contrast.text).toBeGreaterThanOrEqual(4.5);
    expect(contrast.boundary).toBeGreaterThanOrEqual(3);
    await expectNoRelevantConsoleErrors(page);
  });

  test('patient chart tabs and PT start-new-note entry are route-backed', async ({ page }) => {
    requireFixture(
      Boolean(ptPin),
      'Set PTDOC_UI_QA_PIN or PTDOC_UI_QA_PT_PIN to verify PT note-entry coverage.');

    await loginThroughForm(page, ptUsername, ptPin!);
    await gotoInteractive(page, patientChartPath);

    const patientContext = page.getByTestId('patient-context-header');
    await expect(patientContext).toBeVisible();
    await expect(patientContext).toHaveCSS('position', 'sticky');
    await expect(patientContext).toContainText(/DOB:/);
    await expect(patientContext).not.toContainText(/MRN|Email|Phone/i);

    const startNewNote = page.getByRole('link', { name: 'Start New Note', exact: true });
    await expect(startNewNote).toHaveAttribute('href', /\/patient\/[^?]+\?action=new-note$/);

    for (const tabName of ['Notes', 'Documents', 'Communications']) {
      const tab = page.getByTestId(`patient-profile-tab-${tabName.toLowerCase()}`);
      const href = await tab.getAttribute('href');
      expect(href).not.toBeNull();
      expect(href!).toMatch(new RegExp(`\\/patient\\/[^?]+\\?tab=${tabName.toLowerCase()}$`));

      await gotoInteractive(page, href!);
      await expect(page.getByTestId(`patient-profile-panel-${tabName.toLowerCase()}`)).toBeVisible();
      await expect(page).toHaveURL(new RegExp(`\\/patient\\/[^?]+\\?tab=${tabName.toLowerCase()}$`));
    }

    await page.goBack();
    await expect(page.getByTestId('patient-profile-panel-documents')).toBeVisible();
    await page.goForward();
    await expect(page.getByTestId('patient-profile-panel-communications')).toBeVisible();
    await page.reload();
    await waitForAppInteractive(page);
    await expect(page).toHaveURL(/\?tab=communications$/);
    const communications = page.getByTestId('patient-communications-panel');
    await expect(communications).toBeVisible();
    await expect(communications.getByLabel('Patient communication log entries')
      .or(communications.getByText(/No patient communications have been logged/))).toBeVisible();
    await expect(communications.getByRole('alert')).toHaveCount(0);

    const newNoteHref = await startNewNote.getAttribute('href');
    expect(newNoteHref).not.toBeNull();
    const insurance = page.getByRole('link', { name: 'Open Insurance and Authorization page', exact: true });
    await expect(insurance).toHaveCount(1);
    await expect(insurance).toHaveAttribute('href', new URL(page.url()).pathname + '/info');
    await insurance.click();
    await expect(page.getByRole('heading', { name: 'Insurance Policies', exact: true })).toBeVisible();

    await gotoInteractive(page, newNoteHref!);
    await expect(page.getByTestId('patient-note-type-chooser')).toBeVisible();
    await page.getByRole('button', { name: 'Evaluation Note' }).click();
    await expect(page).toHaveURL(/\/patient\/[^/]+\/new-note\?noteType=Evaluation%20Note$/);
    await waitForAppInteractive(page);
    await expectNoRelevantConsoleErrors(page);
  });

  test('notes list exposes bounded pagination when more results are available', async ({ page }) => {
    await authenticateIfNeeded(page);
    await gotoInteractive(page, '/notes');

    const loadMore = page.locator('.notes-recent-load-more');
    if (await loadMore.count() === 0) {
      requireFixture(false, 'Seed data does not have more than one page of notes.');
    }

    const initialCards = await page.locator('.note-card').count();
    await loadMore.click();
    await expect.poll(() => page.locator('.note-card').count()).toBeGreaterThan(initialCards);
    await expectNoRelevantConsoleErrors(page);
  });

  test('PT Continue Draft and PTA View/PDF Tools actions route to the expected workspace boundary', async ({ page }) => {
    requireFixture(
      Boolean(ptPin && ptaUsername && ptaPin),
      'Set PT and PTA audit-remediation credentials.');

    await loginThroughForm(page, ptUsername, ptPin!);
    await gotoInteractive(page, '/notes?status=Draft');
    const continueDraft = page.getByRole('button', { name: /^Continue Draft / }).first();
    if (await continueDraft.count() === 0) {
      requireFixture(false, 'The PT fixture has no editable draft note.');
    }
    await continueDraft.click();
    await expect(page).toHaveURL(/\/patient\/[^/]+\/note\/[^?]+$/);
    await waitForAppInteractive(page);

    await loginThroughForm(page, ptaUsername!, ptaPin!);
    await gotoInteractive(page, '/notes');
    const view = page.getByRole('button', { name: /^View / }).first();
    if (await view.count() === 0) {
      requireFixture(false, 'The PTA fixture has no view-only note boundary.');
    }
    await view.click();
    await expect(page).toHaveURL(/\/patient\/[^/]+\/note\/[^?]+$/);
    await waitForAppInteractive(page);

    await gotoInteractive(page, '/notes');
    const pdfTools = page.getByRole('button', { name: /^Open PDF tools for / }).first();
    await expect(pdfTools).toBeEnabled();
    await pdfTools.click();
    await expect(page).toHaveURL(/\/patient\/[^/]+\/note\/[^?]+\?section=review$/);
    await waitForAppInteractive(page);
    await expectNoRelevantConsoleErrors(page);
  });

  test('intake pain severity validation and body-map keyboard selection are reachable', async ({ page }) => {
    requireFixture(Boolean(intakePath), 'Set PTDOC_UI_QA_INTAKE_PATH to a safe editable intake route.');

    await authenticateIfNeeded(page);
    await gotoInteractive(page, intakePath!);

    await advanceToPainDetailsIfPossible(page);

    const bodyRegion = page.locator('.body-svg-selector__region').first();
    const initialPressed = await bodyRegion.getAttribute('aria-pressed');
    await bodyRegion.focus();
    const focusedScrollY = await page.evaluate(() => window.scrollY);
    await page.keyboard.press('Space');
    await expect(bodyRegion).toHaveAttribute('aria-pressed', initialPressed === 'true' ? 'false' : 'true');
    await expect.poll(() => page.evaluate(() => window.scrollY)).toBe(focusedScrollY);

    const continueButton = page.getByTestId('continue-button');
    if (await continueButton.isEnabled()) {
      await continueButton.click();
      await expect(page.getByText('Select a pain severity score before continuing.')).toBeVisible();
      const slider = page.locator("input[type='range'][aria-label='Pain severity from 0 to 10']");
      await slider.evaluate(element => {
        (element as HTMLInputElement).value = '0';
        element.dispatchEvent(new Event('input', { bubbles: true }));
      });
      await continueButton.click();
      await expect(page.getByText('Select a pain severity score before continuing.')).toHaveCount(0);
    }

    await expectNoRelevantConsoleErrors(page);
  });

  test('writable note workspace saves draft intervention/CPT/HEP edits when a PT fixture is supplied', async ({ page }) => {
    requireFixture(
      Boolean(writableNoteWorkspacePath && ptPin),
      'Set PTDOC_UI_QA_WRITABLE_NOTE_WORKSPACE_PATH and PTDOC_UI_QA_PIN (or PTDOC_UI_QA_PT_PIN) for a PT-role draft session.');

    await loginThroughForm(page, ptUsername, ptPin!);
    await gotoInteractive(page, writableNoteWorkspacePath!);
    await expect(page.locator('[data-testid="note-workspace-page"]')).toBeVisible();

    await page.getByRole('tab', { name: /Plan|Interventions/i }).first().click();
    await expect(page.getByText(/CPT|Intervention|HEP/i).first()).toBeVisible();

    const cptSelector = page.locator('[data-testid="plan-intervention-cpt"], select')
      .filter({ hasText: '97110' })
      .first();
    if (await cptSelector.count() > 0) {
      const optionValue = await cptSelector.locator('option').filter({ hasText: '97110' }).first().getAttribute('value');
      if (optionValue) {
        await cptSelector.selectOption(optionValue);
      }
    }

    const hepCheckbox = page.getByRole('checkbox', { name: /HEP|home exercise/i }).first();
    if (await hepCheckbox.count() > 0) {
      await hepCheckbox.check({ force: true });
    }

    await page.getByRole('button', { name: /Save Draft/i }).click();
    await expect(page.getByText(/saved|draft saved/i)).toBeVisible();
    await page.reload();
    await waitForAppInteractive(page);
    await expect(page.locator('[data-testid="note-workspace-page"]')).toBeVisible();
    await expectNoRelevantConsoleErrors(page);
  });

  test('evaluation draft saves an exact functional limitation value and cleanup survives a second reload', async ({ page }) => {
    requireFixture(
      Boolean(evaluationDraftPath && ptPin),
      'Set PTDOC_UI_QA_EVALUATION_DRAFT_PATH and PTDOC_UI_QA_PIN (or PTDOC_UI_QA_PT_PIN).');

    await loginThroughForm(page, ptUsername, ptPin!);
    await gotoInteractive(page, evaluationDraftPath!);

    const field = page.locator('#additional-functional-limitations');
    await expect(field).toBeVisible();
    const originalValue = await field.inputValue();
    const exactValue = `Beta persistence ${Date.now()} | stairs, 2 flights; carry 18 lb.`;
    let mutationAttempted = false;

    try {
      await waitForAppInteractive(page);
      await field.fill(exactValue);
      await expect(field).toHaveValue(exactValue);
      mutationAttempted = true;
      await page.getByRole('button', { name: /Save Draft/i }).click();
      await expect(page.getByText(/saved|draft saved/i)).toBeVisible();
      await waitForAppInteractive(page);
      await expect(field).toHaveValue(exactValue);
      await page.reload();
      await waitForAppInteractive(page);
      await expect(field).toHaveValue(exactValue);
    } finally {
      if (mutationAttempted) {
        await gotoInteractive(page, evaluationDraftPath!);
        await expect(field).toBeVisible();
        await field.fill(originalValue);
        await expect(field).toHaveValue(originalValue);
        await waitForAppInteractive(page);
        await page.getByRole('button', { name: /Save Draft/i }).click();
        await expect(page.getByText(/saved|draft saved/i)).toBeVisible();
        await waitForAppInteractive(page);
        await page.reload();
        await waitForAppInteractive(page);
        await expect(field).toHaveValue(originalValue);
      }
    }

    await expectNoRelevantConsoleErrors(page);
  });

  test('two evaluation sessions retain the local draft and offer an explicit stale-write choice', async ({ page, context }) => {
    requireFixture(
      Boolean(evaluationDraftPath && ptPin),
      'Set PTDOC_UI_QA_EVALUATION_DRAFT_PATH and PTDOC_UI_QA_PIN (or PTDOC_UI_QA_PT_PIN).');

    await loginThroughForm(page, ptUsername, ptPin!);
    const secondPage = await context.newPage();
    attachConsoleCapture(secondPage);
    await gotoInteractive(page, evaluationDraftPath!);
    await gotoInteractive(secondPage, evaluationDraftPath!);

    const firstField = page.locator('#additional-functional-limitations');
    const secondField = secondPage.locator('#additional-functional-limitations');
    await expect(firstField).toBeVisible();
    await expect(secondField).toBeVisible();
    const originalValue = await firstField.inputValue();
    const firstValue = `First session ${Date.now()}`;
    const staleLocalValue = `Second session ${Date.now()}`;

    await firstField.fill(firstValue);
    await page.getByRole('button', { name: /Save Draft/i }).click();
    await expect(page.getByText(/saved|draft saved/i)).toBeVisible();

    await secondField.fill(staleLocalValue);
    await secondPage.getByRole('button', { name: /Save Draft/i }).click();
    await expect(secondPage.getByText('This note changed in another session')).toBeVisible();
    await expect(secondField).toHaveValue(staleLocalValue);
    await expect(secondPage.getByRole('button', { name: 'Stay here' })).toBeVisible();
    await secondPage.getByRole('button', { name: 'Reload latest' }).click();
    await expect(secondField).toHaveValue(firstValue);

    await page.reload();
    await waitForAppInteractive(page);
    await firstField.fill(originalValue);
    await page.getByRole('button', { name: /Save Draft/i }).click();
    await expect(page.getByText(/saved|draft saved/i)).toBeVisible();
    await page.reload();
    await waitForAppInteractive(page);
    await expect(firstField).toHaveValue(originalValue);

    await secondPage.close();
    await expectNoRelevantConsoleErrors(page);
  });
});

async function advanceToPainDetailsIfPossible(page: Page) {
  const bodyRegion = page.locator('.body-svg-selector__region').first();
  if (await bodyRegion.isVisible().catch(() => false)) {
    return;
  }

  for (let attempt = 0; attempt < 3; attempt += 1) {
    const continueButton = page.getByTestId('continue-button');
    if (await continueButton.isVisible().catch(() => false)) {
      await continueButton.click();
      if (await bodyRegion.isVisible().catch(() => false)) {
        return;
      }
    }
  }

  requireFixture(
    false,
    'The configured intake fixture cannot reach the editable body-map pain-details step.');
}

async function gotoProtectedRouteExpectingLogin(page: Page, route: string) {
  try {
    await page.goto(route, { waitUntil: 'domcontentloaded' });
  } catch (error) {
    if (!String(error).includes('net::ERR_ABORTED')) {
      throw error;
    }
  }

  await waitForAppInteractive(page);
  await expect(page.locator('#username')).toBeVisible();
}

async function expectProtectedRoutesRequireLogin(browser: Browser, routes: string[]) {
  for (const route of routes) {
    const context = await browser.newContext({ baseURL: webBaseUrl });
    const page = await context.newPage();
    try {
      await gotoProtectedRouteExpectingLogin(page, route);
    } finally {
      await context.close();
    }
  }
}

async function loginThroughForm(page: Page, username: string, pin: string) {
  attachConsoleCapture(page);
  await page.context().clearCookies();
  await gotoInteractive(page, '/login');
  await page.locator('#username').fill(username);
  await page.locator('#pin').fill(pin);
  await page.locator('form[data-testid="login-form"] button[type="submit"]').click();
  await page.waitForLoadState('domcontentloaded');
  await expect(page.locator('#username')).toHaveCount(0);
  await waitForAppInteractive(page);
}

async function gotoInteractive(page: Page, path: string) {
  await page.goto(path);
  await page.waitForLoadState('domcontentloaded');
  await waitForAppInteractive(page);
}

function requireFixture(condition: boolean, message: string) {
  if (condition) {
    return;
  }

  if (requireFullFixtures) {
    throw new Error(`Full-fixture precondition failed: ${message}`);
  }

  test.skip(true, message);
}

async function setTheme(page: Page, theme: 'light' | 'dark') {
  await page.evaluate(value => {
    localStorage.setItem('ptdoc-theme', value);
    if (window.ptdocTheme?.setTheme) {
      window.ptdocTheme.setTheme(value);
      return;
    }

    document.documentElement.classList.toggle('dark', value === 'dark');
  }, theme);
}

declare global {
  interface Window {
    ptdocTheme?: {
      setTheme: (theme: 'light' | 'dark') => void;
    };
  }
}
