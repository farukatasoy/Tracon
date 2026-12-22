// The home page's console crops, declared once: which E2E screenshot each crop
// comes from, the region it frames, the widths it is written at, and the exact
// screenshot it was framed on.
//
// build-landing-crops.mjs writes the files; check-content.mjs checks the same
// facts without writing anything, so a pull request that recaptures the console
// or renames a crop fails in the content gate that CI runs on every PR, not first
// at deploy. Only node:crypto and node:fs are used here for that reason: the
// content gate runs without `npm ci`.

import { createHash } from 'node:crypto';
import { existsSync, readFileSync } from 'node:fs';
import { join } from 'node:path';

// A recapture (TRACON_UI_SCREENSHOTS=1) changes these files. Put the new hash
// here only after opening public/landing/<crop>*.avif and confirming the crop
// still frames what CROPS says it frames.
export const CAPTURE_PINS = {
  'approvals.png': 'e5d30e3cb933f79789a4fb63d622586da200a9405afd72210f7b1d3d0043cea1',
  'approvals-light.png': '8c7158c90e18433c46c8c6bba1cfe1dd3f3200a9ae9ab4b3734179fe7f2b59a8',
  'run-detail.png': 'affe9b06ff515946df801185d8d3dc4a26c38621eff874e78f7a153e0e894d14',
  'run-detail-light.png': '7e121e771d6082c9f47fea1052198294afd0749bd205a34d688bc4bfe47e01a2',
  'runs.png': '5aab3803b1b26bbb62c92b94f944d39403841abed958d74708e5b18e43878769',
  'runs-light.png': '0bf747c8e3c4d6915e3a73afc09c41b0cf703635b4b4e241adc15a6faf8f7837',
  'agent-detail.png': '8c8018dc526f497ff95045bba0402bb1926e9370d6d3975b04724d7b534b017b',
  'agent-detail-light.png': '3f63d61eaedff929d64c17f323ece0e22fff5bddd1548edbfb4eac6ffa91a65c',
  'workflows.png': 'bf3c06dfc1d87381c19c0768990e690bf86a7df30493c75a6bf972e25973d1ca',
  'workflows-light.png': '4a239b89c65037696afeb292e93f306e2a39a3c375658207345d25485661e04e',
  'jobs.png': 'dd260deca1548546a71c03a9af8962979bee33460f7ac4c7d80ab91e5533db0b',
  'jobs-light.png': 'acc1ffdedd9b7218cdbb23245368a1b46177d8527d32d40625a0cce667f1fd6f',
};

// Regions in source pixels (the captures are 2x). They start below the console's
// top bar, so the build version it prints never reaches the home page. A crop is
// shown only where it renders at two thirds of 1:1 or larger; index.mdx switches
// the wide and narrow crops at the widths that keep that true. The wide crops'
// 1x width also gets a WebP: it is the <img> fallback for a browser without AVIF.
export const CROPS = [
  {
    name: 'approvals-wide',
    source: 'approvals',
    frames: 'the Approvals heading, its note, and the cancel_order row for ORD-7 with Approve and Reject',
    region: { left: 536, top: 118, width: 2224, height: 448 },
    widths: [1112, 2224],
    fallback: true,
  },
  {
    name: 'approvals-narrow',
    source: 'approvals',
    frames: 'the TOOL cell of the cancel_order row: Order ORD-7, cancel_order, its message',
    region: { left: 536, top: 330, width: 620, height: 236 },
    widths: [310, 620],
  },
  {
    name: 'run-transcript-wide',
    source: 'run-detail',
    frames: 'the transcript with reserve_stock marked failed and its argument orderId=ORD-9',
    region: { left: 548, top: 566, width: 1086, height: 310 },
    widths: [543, 1086],
    fallback: true,
  },
  {
    name: 'run-transcript-narrow',
    source: 'run-detail',
    frames: 'the same failed reserve_stock call, narrower',
    region: { left: 548, top: 566, width: 872, height: 310 },
    widths: [436, 872],
  },
  // The four console strip crops are about 1000 source pixels wide: 500 to 520 px
  // of the real console, so a 343 px column (a 375 px viewport) still shows them
  // at two thirds of 1:1. The jobs crop stops before the cron column, whose
  // heading and first cell would otherwise be cut in half.
  {
    name: 'console-runs',
    source: 'runs',
    frames: 'the runs table: six rows with run id, agent and status, one awaiting approval and one awaiting input',
    region: { left: 544, top: 636, width: 1040, height: 460 },
    widths: [520, 1040],
    fallback: true,
  },
  {
    name: 'console-agent',
    source: 'agent-detail',
    frames: 'the Summary panel of the support agent: name, source, provider, model and the get_order_status tool',
    region: { left: 544, top: 386, width: 1040, height: 580 },
    widths: [520, 1040],
    fallback: true,
  },
  {
    name: 'console-workflows',
    source: 'workflows',
    frames: 'the workflows table: five rows with name, description and pattern',
    region: { left: 544, top: 446, width: 1040, height: 546 },
    widths: [520, 1040],
    fallback: true,
  },
  {
    name: 'console-jobs',
    source: 'jobs',
    frames: 'the nightly-summary schedule and the two recent jobs with handler key and target',
    region: { left: 544, top: 322, width: 1000, height: 640 },
    widths: [500, 1000],
    fallback: true,
  },
];

export const THEMES = ['', '-light'];

/** Every file the crops produce, by published name (`approvals-wide-light-1112.avif`). */
export function landingFiles() {
  return CROPS.flatMap((crop) =>
    THEMES.flatMap((theme) =>
      crop.widths.flatMap((width, index) => {
        const stem = `${crop.name}${theme}-${width}`;
        return crop.fallback && index === 0 ? [`${stem}.avif`, `${stem}.webp`] : [`${stem}.avif`];
      }),
    ),
  );
}

/** Errors for every source screenshot that no longer matches its pin. */
export function capturePinErrors(screenshotsDir) {
  const errors = [];
  for (const [file, pin] of Object.entries(CAPTURE_PINS)) {
    const path = join(screenshotsDir, file);
    if (!existsSync(path)) {
      errors.push(`Console capture ${file} is missing; the home page crops are cut from it.`);
      continue;
    }
    const hash = createHash('sha256').update(readFileSync(path)).digest('hex');
    if (hash !== pin) {
      const crops = CROPS.filter((crop) => file.startsWith(`${crop.source}.`) || file.startsWith(`${crop.source}-light.`));
      errors.push(
        `Console capture ${file} changed (sha256 ${hash}). Put that hash in CAPTURE_PINS in ` +
          `docs-site/scripts/landing-captures.mjs, run node scripts/build-landing-crops.mjs, and open ` +
          `public/landing/${crops.map((crop) => `${crop.name}*`).join(', ')} to confirm they still frame: ` +
          `${crops.map((crop) => crop.frames).join('; ')}.`,
      );
    }
  }
  return errors;
}

/**
 * The content gate's check: the pins hold, and the home page references exactly
 * the files the crops produce. `srcset` candidates are included, which the link
 * gate does not read.
 */
export function checkLandingCaptures(siteRoot, docsRoot) {
  const errors = capturePinErrors(join(siteRoot, 'public/screenshots'));
  const landing = readFileSync(join(docsRoot, 'index.mdx'), 'utf8');
  const referenced = new Set([...landing.matchAll(/(?<=["\s])\/landing\/([\w.-]+)/g)].map((match) => match[1]));
  const produced = new Set(landingFiles());

  for (const file of referenced) {
    if (!produced.has(file)) errors.push(`index.mdx references /landing/${file}, which no crop produces.`);
  }
  for (const file of produced) {
    if (!referenced.has(file)) errors.push(`The crop file /landing/${file} is produced but index.mdx never uses it.`);
  }
  return errors;
}
