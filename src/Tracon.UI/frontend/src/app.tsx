import { Fragment, type ReactNode } from 'react';
import { AccessGate } from './components/access-gate';
import { Layout } from './components/layout';
import { effectiveMeta, useReadOnlyTarget } from './components/tenant-switcher';
import { useTargetTenant } from './lib/tenant';
import { Empty, LinkButton, Panel } from './components/ui';
import { useT } from './lib/i18n';
import { useRoute, type RouteDefinition } from './lib/router';
import { DashboardScreen } from './screens/dashboard';
import { AgentsScreen } from './screens/agents';
import { AgentDetailScreen } from './screens/agent-detail';
import { AgentEditorScreen } from './screens/agent-editor';
import { SkillsScreen } from './screens/skills';
import { SkillEditorScreen } from './screens/skills/skill-editor';
import { PlaygroundScreen } from './screens/playground';
import { SessionsScreen } from './screens/sessions';
import { SessionDetailScreen } from './screens/session-detail';
import { RunsScreen } from './screens/runs';
import { WorkflowsScreen } from './screens/workflows';
import { WorkflowEditorScreen } from './screens/workflow-editor';
import { WorkflowDetailScreen } from './screens/workflow-detail';
import { JobsScreen } from './screens/jobs';
import { JobDetailScreen } from './screens/job-detail';
import { EvalsScreen } from './screens/evals';
import { EvalSuiteDetailScreen } from './screens/eval-detail';
import { EvalRunDetailScreen } from './screens/eval-run-detail';
import { ExperimentsScreen } from './screens/experiments';
import { ExperimentDetailScreen } from './screens/experiment-detail';
import { RunDetailScreen } from './screens/run-detail';
import { ToolsScreen } from './screens/tools';
import { ModelsScreen } from './screens/models';
import { KnowledgeScreen } from './screens/knowledge';
import { McpScreen } from './screens/mcp';
import { TriggerEditorScreen, TriggersScreen } from './screens/triggers';
import { TransferScreen } from './screens/transfer';
import { ApprovalsScreen } from './screens/approvals';
import { SettingsScreen } from './screens/settings';
import { AuditScreen } from './screens/audit';
import { DiagnosticsScreen } from './screens/diagnostics';
import { PrivacyScreen } from './screens/privacy';
import { TenantsScreen } from './screens/tenants';
import type { TraconMetaResponse as Meta } from '@tracon/client';

/**
 * Route table.
 *
 * Order matters: a literal segment must come before the dynamic pattern that
 * would also match it, so `agents/new` is registered above `agents/:name`.
 */
export const routes = (meta: Meta, readingMeta: Meta = meta, visitingTenant = false): RouteDefinition[] => [
  { pattern: '', render: () => <DashboardScreen meta={meta} /> },
  { pattern: 'dashboard', render: () => <DashboardScreen meta={meta} /> },
  { pattern: 'agents', render: () => <AgentsScreen meta={meta} /> },
  { pattern: 'agents/new', render: () => <AgentEditorScreen /> },
  {
    pattern: 'agents/:name',
    render: (params) => <AgentDetailScreen name={params['name'] ?? ''} meta={meta} />,
  },
  { pattern: 'agents/:name/edit', render: (params) => <AgentEditorScreen name={params['name'] ?? ''} /> },
  { pattern: 'skills', render: () => <SkillsScreen meta={meta} /> },
  { pattern: 'skills/new', render: () => <SkillEditorScreen /> },
  { pattern: 'skills/:name/edit', render: (params) => <SkillEditorScreen name={params['name'] ?? ''} /> },
  // The playground talks through the OpenAI-compatible conversation route and the voice socket, which run in the
  // caller's own tenant and refuse the target tenant header; while another tenant is shown it would start nothing,
  // or start it in the wrong tenant.
  {
    pattern: 'playground',
    render: () => (visitingTenant ? <PlaygroundUnavailable /> : <PlaygroundScreen />),
  },
  {
    pattern: 'playground/:name',
    render: (params) => (visitingTenant ? <PlaygroundUnavailable /> : <PlaygroundScreen name={params['name'] ?? ''} />),
  },
  { pattern: 'sessions', render: () => <SessionsScreen meta={meta} /> },
  {
    pattern: 'sessions/:id',
    render: (params) => <SessionDetailScreen id={params['id'] ?? ''} canOperate={meta.roles.canOperate} />,
  },
  { pattern: 'workflows', render: () => <WorkflowsScreen meta={meta} /> },
  { pattern: 'workflows/new', render: () => <WorkflowEditorScreen /> },
  {
    pattern: 'workflows/:name',
    // Keyed by name: moving to another workflow is a new screen, not this one
    // with a new title. Without it the previous workflow's stream, run and
    // output carried over — and its stream could write ITS run into the new
    // workflow's address.
    render: (params) => (
      <WorkflowDetailScreen key={params['name']} name={params['name'] ?? ''} meta={meta} />
    ),
  },
  {
    pattern: 'workflows/:name/edit',
    render: (params) => <WorkflowEditorScreen name={params['name'] ?? ''} />,
  },
  { pattern: 'jobs', render: () => <JobsScreen meta={meta} /> },
  { pattern: 'jobs/:id', render: (params) => <JobDetailScreen id={params['id'] ?? ''} meta={meta} /> },
  { pattern: 'evals', render: () => <EvalsScreen meta={meta} /> },
  { pattern: 'evals/runs/:id', render: (params) => <EvalRunDetailScreen id={params['id'] ?? ''} /> },
  {
    pattern: 'evals/:name',
    render: (params) => <EvalSuiteDetailScreen name={params['name'] ?? ''} meta={meta} />,
  },
  { pattern: 'experiments', render: () => <ExperimentsScreen meta={meta} /> },
  {
    pattern: 'experiments/:name',
    render: (params) => <ExperimentDetailScreen name={params['name'] ?? ''} meta={meta} />,
  },
  { pattern: 'runs', render: () => <RunsScreen /> },
  {
    pattern: 'runs/:id',
    render: (params) => <RunDetailScreen id={params['id'] ?? ''} canOperate={meta.roles.canOperate} />,
  },
  { pattern: 'tools', render: () => <ToolsScreen /> },
  { pattern: 'models', render: () => <ModelsScreen /> },
  { pattern: 'knowledge', render: () => <KnowledgeScreen meta={meta} /> },
  { pattern: 'mcp', render: () => <McpScreen meta={meta} /> },
  { pattern: 'transfer', render: () => <TransferScreen meta={meta} /> },
  { pattern: 'triggers', render: () => <TriggersScreen meta={meta} /> },
  { pattern: 'triggers/new', render: () => <TriggerEditorScreen meta={meta} /> },
  {
    pattern: 'triggers/:name/edit',
    render: (params) => <TriggerEditorScreen name={params['name'] ?? ''} meta={meta} />,
  },
  { pattern: 'approvals', render: () => <ApprovalsScreen meta={meta} /> },
  // The audit trail is only read, so a read-only view of another tenant keeps the operator's roles for it.
  { pattern: 'audit', render: () => <AuditScreen meta={readingMeta} /> },
  // Export is a read, and tenant records name their tenant in the route: both keep the operator's own roles.
  { pattern: 'privacy', render: () => <PrivacyScreen meta={readingMeta} /> },
  { pattern: 'tenants', render: () => <TenantsScreen meta={readingMeta} /> },
  { pattern: 'diagnostics', render: () => <DiagnosticsScreen meta={meta} /> },
  { pattern: 'settings', render: () => <SettingsScreen meta={meta} /> },
];

export function App(): ReactNode {
  return <AccessGate>{(meta) => <Shell meta={meta} />}</AccessGate>;
}

function Shell({ meta }: { meta: Meta }): ReactNode {
  const t = useT();
  const target = useTargetTenant();

  // Another tenant shown read-only: the screens hide what would write. The navigation keeps the operator's roles,
  // because every screen it leads to can still be read.
  const screen = useRoute(routes(effectiveMeta(meta, useReadOnlyTarget()), meta, target !== null));

  return (
    <Layout meta={meta}>
      {/* Keyed by the tenant: a screen's own state (an open stream, a selected row) belongs to the tenant it was
          opened in and must not carry over. */}
      <Fragment key={target ?? ''}>
      {screen ?? (
        <Panel>
          {/* The one screen whose primary action is not "create" but "get back
              to somewhere real". */}
          <Empty
            title={t('shell.notFound.title')}
            action={
              <LinkButton to="dashboard" tone="primary">
                {t('nav.dashboard')}
              </LinkButton>
            }
          >
            {t('shell.notFound.body')}
          </Empty>
        </Panel>
      )}
      </Fragment>
    </Layout>
  );
}

function PlaygroundUnavailable(): ReactNode {
  const t = useT();

  return (
    <Panel>
      <Empty title={t('tenant.playground.title')}>{t('tenant.playground.body')}</Empty>
    </Panel>
  );
}
