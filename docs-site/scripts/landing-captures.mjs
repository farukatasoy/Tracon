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
  'approvals.png': '2c2aba670ca20682adbad94d089ae85be4d0f95ecf40a24d99deb04137da3ed3',
  'approvals-light.png': 'fd5b6a29c9009342877d4a6e43c311e2598813426d23773d00b34fdfccc8e624',
  'run-detail.png': 'c5eb77b2c28970dbe42a260e7108723e7115591b71f571527268e69ead9a1fab',
  'run-detail-light.png': '1312ff8792c25e9994f6f7dc69e760e6b7c4508e2840e3be61abf62978a23030',
  'runs.png': 'e30141c4360300c8589395753f88c29121293306895eda6136e6e2eca98926a9',
  'runs-light.png': '2049ed8f44fc82e93d92ffeb77413da75ef94fbfc42aa70424f9072c57a0a0ac',
  'agent-detail.png': 'c78c9f31fc689c393c9fa9cb12874ebe824e821e9adfe51e34dc0eb54bbd35c4',
  'agent-detail-light.png': '6368e8883e2c89fdb765c36969dda17f0ffa12e45e218105a104dee5a0d294a7',
  'workflows.png': 'ef0c01ef01a52901a486de5b474182f49921f6f47d39714be87344ade22fc03e',
  'workflows-light.png': '287458783d6c165968bfb24c6e18e6bb5c2e1254eb046fc9ff574e58a74ac56d',
  'jobs.png': '289412ded463654dacaf894936aafb1da38e9577eb869ae2e163c614e5b1df35',
  'jobs-light.png': 'a6c5c8d921dd98a526b470f194f3e8a90c79cb304b879f0fa0d0ae41a21548ec',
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
    region: { left: 548, top: 1490, width: 1086, height: 310 },
    widths: [543, 1086],
    fallback: true,
  },
  {
    name: 'run-transcript-narrow',
    source: 'run-detail',
    frames: 'the same failed reserve_stock call, narrower',
    region: { left: 548, top: 1490, width: 872, height: 310 },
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
