import {readSource} from './support/read-source.ts';
import assert from 'node:assert/strict';

import {test} from 'node:test';

const panel = readSource('app/components/ProcessingPanel.tsx', 'utf8');
const hook = readSource('app/components/useProcessingStatus.ts', 'utf8');

test('every processing status uses the shared stage, progress, current-item, and elapsed-time display', () => {
  assert.match(panel, /Stage: \{status\.phase\}/);
  assert.match(panel, /of \$\{status\.total\} \$\{status\.unit\} processed/);
  assert.match(
    panel,
    /status\.processed>0\?`\$\{status\.processed\} \$\{status\.unit\} processed · total not yet known`:`Counting \$\{status\.unit\}…`/
  );
  assert.match(panel, /Current Process <b>\{stageTime\}<\/b>/);
  assert.match(panel, /Total Processing Time <b>\{totalTime\}<\/b>/);
  assert.match(panel, /status\.operationStartedAtMs\?\?startedAt/);
  assert.match(hook, /operationStartedAtMs:operationStart\(current\)/);
  assert.match(hook, /current\?\.state==='running'\?operationStart\(current\):undefined/);
  assert.match(panel, /<b>Current:<\/b>/);
  assert.match(panel, /status\.startedAtMs\?\?now/);
  assert.match(panel, /status\.completedAtMs\?\?now/);
  assert.match(hook, /state:'running',startedAtMs:Date\.now\(\)/);
  assert.match(hook, /current\?\.state==='running'&&current\.phase===phase/);
  assert.match(hook, /startedAtMs:continuesCurrentAction\?current\.startedAtMs:Date\.now\(\)/);
  assert.match(hook, /completedAtMs:Date\.now\(\)/);
});
