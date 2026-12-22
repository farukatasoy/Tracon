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
  'approvals.png': 'e10a0662c9890388c9ab91bf1bdad96f60e4cf27075fc9276607e352cfdd4f7f',
  'approvals-light.png': '17141342a40ae9e93414fc21df49de8f7e8ce5c68257b64de47e39a655d9d1a4',
  'run-detail.png': '31a3d56fbe5d622778c85f8495fb446940b39816dfcbadd60852a62e6861e673',
  'run-detail-light.png': 'fdc69119f8e429245361fa2def2af6fff68faed77eb3a4d818ec70baf4df5294',
  'runs.png': 'fb0d7f3bbe4aaa0ad1639c2d0af4187e04fced58cd5251b1dc374599ab7b0ead',
  'runs-light.png': '27c7b722277bf2f1f139f2b3e14bbec95f7f690c653a0cff20038909dbcc73f6',
  'agent-detail.png': '11a50703fc5583c9c27d4c6dfb74185ce3bbf7633ba62e249075d30b63957844',
  'agent-detail-light.png': 'd31ccdbb41f328460307b6e3d8a68e05c1f1116621b1690f7974f2886f0b80af',
  'workflows.png': 'c2874497b19521f66842fa2e1c4a452df3b4ef18ed3322ae93b18b68daf05626',
  'workflows-light.png': '5f7632127ff6a2e7f831b4d1cebd6a567e44790a0e3a747dc3e6260606dff720',
  'jobs.png': 'b8ef9777fc0953b29bf28684ec8302a531f107dc1c8be42f7e844b40ecc06c17',
  'jobs-light.png': '2d0d051d326b4794bd3b9cdc50279a08388df44ffc47ff0c1cb2a65267dcfbef',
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
