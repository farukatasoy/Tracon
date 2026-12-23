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
  'approvals.png': '4e0c04151cdb82bd0b969a57d1b68bb03c1359d91a84502eb9fab84c34f5b28c',
  'approvals-light.png': '74ffa2d6fbe3480d7f768357d81040f17eab70907220d729bd9b01088ca63b1b',
  'run-detail.png': '1ea862a3eb0bb37664f50314e41c5b7d26a35410ac9690c5757d7143bf66da99',
  'run-detail-light.png': 'f018250eb3962a2f3558cc7b022213407bbff393d538ca56a134a202a8eeaa4d',
  'runs.png': '7c2b7d2c9b40ddf466c2ce1655cdd98700578822e7712027ae2fb2915e93977e',
  'runs-light.png': 'e163323fdd816992f8993ecf2b41b2a4b7338e95eeabe3d72b52cd16a6773195',
  'agent-detail.png': '50215d6df3ed064f7f34fd053679cea8be8ae53c8b378dddb4b9523d10b45092',
  'agent-detail-light.png': '7fc70e15bbb88f0a364118541bd67ace831f8e90cbffa71f277f717efebaeaf9',
  'workflows.png': '62341cadcf8ece849574bf18b53ace3f94a5d89243808f86811dfe5ae3302802',
  'workflows-light.png': 'eb1d099e45851666fe0acec8196c2d1df9a5eae199b8709f2363aad9161b3a23',
  'jobs.png': '2f944789a6694394fc15680ac7f98e18dd0c176c09521fb5019369820fd67b98',
  'jobs-light.png': '6c5b96e57032d147a2f5365801f3d685855f590af67af526992f7ae54535632b',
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
    region: { left: 544, top: 758, width: 1040, height: 460 },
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
