import io
import os
from pathlib import Path
import re
import unittest
from unittest.mock import call, patch

import yaml

import weekly_regression as weekly


SHA = 'a' * 40
TARGET = 'MediaOps RT'
RC = 'MediaOps RC'
REPO_ENV = {'GITHUB_SERVER_URL': 'https://github.com', 'GITHUB_REPOSITORY': 'owner/plan'}


def gate(backend, result):
    record = dict(target=TARGET, sha=SHA, backend=backend, gate=result, legacy='skipped', qaops='skipped')
    record[backend] = result
    return record


def job(name, conclusion, *steps, attempt=1):
    return {'name': name, 'conclusion': conclusion, 'run_attempt': attempt,
            'steps': [dict(name=n, conclusion=c) for n, c in steps]}


def passing_weekly_cases():
    cases = {}
    run_id = 0
    for target, branch, sha, backends in (('rt', 'main', SHA, ('qaops', 'legacy')),
                                         ('rc', '2.0.X', 'c' * 40, ('qaops',))):
        source = {'branch': branch, 'sha': sha}
        cases[f'{target}_source'] = {'result': 'success', 'outputs': source}
        for backend in backends:
            run_id += 1
            case = dict(source, first='passed', run_id=str(run_id))
            cases[f'{target}_{backend}'] = {'result': 'success', 'outputs': case}
    return cases


class WorkflowTests(unittest.TestCase):
    def test_sunday_and_manual_use_three_cases_and_rt_legacy_waits_only_for_qaops_to_finish(self):
        path = Path(__file__).resolve().parents[1] / 'workflows' / 'Plan-Weekly.yml'
        workflow = yaml.load(path.read_text(encoding='utf-8'), Loader=yaml.BaseLoader)
        self.assertEqual(workflow['name'], 'Plan Weekly')
        self.assertCountEqual(workflow['on'], ['schedule', 'workflow_dispatch'])
        self.assertEqual(workflow['on']['schedule'], [{'cron': '0 1 * * 0'}])
        jobs = workflow['jobs']
        cases = {name: job for name, job in jobs.items() if 'uses' in job}
        self.assertCountEqual(cases, ['rt_qaops', 'rt_legacy', 'rc_qaops'])
        for target in ('rt', 'rc'):
            source = f'{target}_source'
            self.assertNotIn('needs', jobs[source])
            self.assertEqual(jobs[source]['env']['TARGET_ENV'], f'MediaOps {target.upper()}')
            self.assertEqual(jobs[f'{target}_qaops']['needs'], source)
            self.assertNotIn('if', jobs[f'{target}_qaops'])
        for name, case in cases.items():
            target, backend = name.split('_')
            self.assertEqual(case['uses'], './.github/workflows/Plan-Weekly-Case.yml')
            self.assertEqual(case['with'], {
                'target': f'MediaOps {target.upper()}', 'backend': backend,
                'branch': '${{ needs.%s_source.outputs.branch }}' % target,
                'sha': '${{ needs.%s_source.outputs.sha }}' % target,
            })
        self.assertCountEqual(jobs['rt_legacy']['needs'], ['rt_source', 'rt_qaops'])
        self.assertEqual(jobs['rt_legacy']['if'], "${{ !cancelled() && needs.rt_source.result == 'success' }}")
        self.assertCountEqual(jobs['results']['needs'], ['rt_source', 'rc_source', *cases])
        self.assertEqual(jobs['results']['if'], '${{ !cancelled() }}')

    @patch.object(weekly.time, 'sleep')
    @patch.object(weekly, 'api')
    def test_weekly_observer_outlasts_a_child_that_uses_the_whole_qaops_budget(self, api, sleep):
        path = Path(__file__).resolve().parents[1] / 'workflows' / 'Plan-CICD.yml'
        workflow = yaml.load(path.read_text(encoding='utf-8'), Loader=yaml.BaseLoader)
        steps = workflow['jobs']['qaops_integration_tests']['steps']
        command = next(step['run'] for step in steps if step.get('id') == 'qaops')
        budget = int(re.search(r"'--timeout-in-seconds', '(\d+)'", command)[1])
        # The jobs before and after QAOps took up to six minutes in recent weekly runs.
        finished = budget + 10 * 60
        api.side_effect = [{'run_attempt': 1, 'status': 'in_progress'},
                           {'run_attempt': 1, 'status': 'completed', 'conclusion': 'success'}]
        with patch.object(weekly.time, 'monotonic', side_effect=[0, 0, finished]):
            self.assertEqual(weekly.wait_for_attempt('actions/runs/1', 1), 'success')

    def test_pushes_to_approved_main_and_rc_prs_start_rechecked_regression(self):
        workflows = Path(__file__).resolve().parents[1] / 'workflows'
        cicd = yaml.load((workflows / 'Plan-CICD.yml').read_text(encoding='utf-8'), Loader=yaml.BaseLoader)['jobs']
        validation = cicd['tag_branch_validation']
        approval = next(step for step in validation['steps'] if step.get('id') == 'pr_approval')
        for guard in ("github.event.action == 'synchronize'", '!github.event.pull_request.draft',
                      'github.event.pull_request.head.repo.full_name == github.repository',
                      "steps.regression_environment.outputs.environment != ''"):
            self.assertIn(guard, approval['if'])
        self.assertIn("steps.pr_approval.outputs.result == 'true'", validation['outputs']['integration_required'])
        legacy = yaml.load((workflows / 'Plan-Regression.yml').read_text(encoding='utf-8'), Loader=yaml.BaseLoader)['jobs']
        rechecks = [step for job in (*cicd.values(), *legacy.values()) for step in job.get('steps', [])
                    if step.get('name', '').startswith('Recheck PR approval')]
        self.assertEqual(len(rechecks), 2)
        for step in rechecks:
            self.assertIn("github.event_name == 'pull_request'", step['if'])


@patch.dict(os.environ, REPO_ENV)
class DispatchTests(unittest.TestCase):
    @patch.object(weekly, 'output')
    @patch.object(weekly, 'api')
    def test_numeric_rc_is_resolved_once_for_qaops(self, api, output):
        def branch(name, sha):
            return {'name': name, 'commit': {'sha': sha}}

        api.side_effect = [
            [[branch('2.9.X', 'b' * 40), branch('backup_9.0.X', 'c' * 40)], [branch('2.10.X', SHA)]],
            {'workflow_run_id': 123},
        ]
        branch_name, sha = weekly.target_source(RC)
        weekly.dispatch(RC, 'qaops', branch_name, sha)
        self.assertEqual(api.call_args_list, [
            call('branches?per_page=100', paginate=True),
            call('actions/workflows/Plan-CICD.yml/dispatches', post={
                'ref': '2.10.X', 'inputs': {'target_env': RC, 'use_qaops': 'true', 'source_sha': SHA}}),
        ])
        self.assertIn(call('run_id', 123), output.call_args_list)

    @patch.object(weekly, 'output')
    @patch.object(weekly, 'api')
    def test_rt_legacy_uses_the_same_pin_after_a_rejected_qaops_dispatch(self, api, output):
        api.side_effect = [{'name': 'main', 'commit': {'sha': SHA}}, RuntimeError('dispatch rejected'),
                           {'workflow_run_id': 124}]
        branch, sha = weekly.target_source(TARGET)
        with self.assertRaisesRegex(RuntimeError, 'dispatch rejected'):
            weekly.dispatch(TARGET, 'qaops', branch, sha)
        weekly.dispatch(TARGET, 'legacy', branch, sha)
        self.assertEqual(api.call_args_list, [
            call('branches/main'),
            call('actions/workflows/Plan-CICD.yml/dispatches', post={
                'ref': 'main', 'inputs': {'target_env': TARGET, 'use_qaops': 'true', 'source_sha': SHA}}),
            call('actions/workflows/Plan-CICD.yml/dispatches', post={
                'ref': 'main', 'inputs': {'target_env': TARGET, 'use_qaops': 'false', 'source_sha': SHA}}),
        ])
        self.assertIn(call('run_id', 124), output.call_args_list)

    @patch.object(weekly, 'api')
    def test_neither_weekly_trigger_can_dispatch_rc_legacy(self, api):
        for event in ('schedule', 'workflow_dispatch'):
            with self.subTest(event=event), patch.dict(os.environ, GITHUB_EVENT_NAME=event):
                with self.assertRaisesRegex(ValueError, 'Unexpected weekly case'):
                    weekly.dispatch(RC, 'legacy', '2.0.X', SHA)
        api.assert_not_called()

    @patch.object(weekly, 'api')
    def test_no_case_can_dispatch_without_the_target_pin(self, api):
        for target, backend in ((TARGET, 'qaops'), (TARGET, 'legacy'), (RC, 'qaops')):
            with self.subTest(target=target, backend=backend):
                with self.assertRaisesRegex(ValueError, 'branch and full source SHA'):
                    weekly.dispatch(target, backend, '', '')
        api.assert_not_called()

    @patch.dict(os.environ, {'TARGET_ENV': RC}, clear=True)
    @patch.object(weekly, 'output')
    @patch.object(weekly, 'api', side_effect=[[], {'name': 'main', 'commit': {'sha': SHA}}])
    def test_no_rc_does_not_prevent_pinning_rt_before_dispatch(self, api, output):
        with self.assertRaisesRegex(ValueError, 'No numeric'):
            weekly.main('source')
        output.assert_not_called()
        os.environ['TARGET_ENV'] = TARGET
        self.assertEqual(weekly.main('source'), 0)
        self.assertEqual(output.call_args_list, [call('branch', 'main'), call('sha', SHA)])

    @patch.object(weekly, 'output')
    @patch.object(weekly, 'api', return_value=None)
    def test_dispatch_without_run_id_is_not_replayed(self, api, output):
        with self.assertRaisesRegex(RuntimeError, 'no workflow run ID'):
            weekly.dispatch(RC, 'qaops', '2.0.X', SHA)
        api.assert_called_once()
        self.assertNotIn(call('run_id', None), output.call_args_list)


class RegressionResultTests(unittest.TestCase):
    def test_green_child_requires_matching_source_backend_target_and_executed_gate(self):
        record = gate('qaops', 'success')
        jobs = [job('QAOps Integration Tests', 'success')]
        self.assertEqual(weekly.classify('success', record, jobs, TARGET, 'qaops', SHA), 'passed')
        for change in ({'sha': 'b' * 40}, {'target': RC}, {'backend': 'legacy'},
                       {'gate': 'skipped'}, {'qaops': 'skipped'}, {'legacy': 'success'}):
            with self.subTest(change=change):
                self.assertEqual(weekly.classify('success', record | change, jobs, TARGET, 'qaops', SHA), 'incomplete')

    def test_qaops_cli_distinguishes_test_execution_from_setup_and_timeouts(self):
        execution = 'pipeline_ExecuteMediaOpsPlanIntegrationTests - Ok'
        runner_error = 'pipeline_ExecuteMediaOpsPlanIntegrationTests - Fail: Exception during MediaOps Plan integration test execution.'
        passing = 'HappyPathCrud_ElementLink - Ok'
        failing = 'HappyPathCrud_ElementLink - Fail: Assert.IsTrue failed.'
        pipeline_error = 'PowerShell Failure - Fail: error in the package pipeline'
        phase_error = 'General Phase Failure - Fail: Failure during installation of dependencies'
        for status, rows, expected in (
            ('OK', [passing, execution], 'passed'), ('TESTSFAILED', [failing, execution], 'failed'),
            ('TESTSFAILED', [pipeline_error], 'incomplete'), ('TESTSFAILED', [passing, execution, pipeline_error], 'incomplete'),
            ('TESTSFAILED', [phase_error], 'incomplete'), ('TESTSFAILED', [passing, execution, phase_error], 'incomplete'),
            ('TESTSFAILED', [failing], 'incomplete'), ('TESTSFAILED', [failing, runner_error], 'incomplete'),
            ('TESTSFAILED', [failing, execution, runner_error], 'incomplete'),
            ('OK', [passing], 'incomplete'), ('OK', [execution], 'incomplete'),
            ('OK', [failing, execution], 'incomplete'),
            ('FAIL', [failing, execution], 'incomplete'), ('TIMEOUT', [failing, execution], 'incomplete'),
            ('CANCELLED', [failing, execution], 'incomplete'),
        ):
            with self.subTest(status=status, rows=rows):
                self.assertEqual(weekly.qaops_outcome({'STATUS': status, 'LOG_LINES': rows}), expected)

    def test_qaops_retries_only_a_confirmed_terminal_test_failure(self):
        record = gate('qaops', 'failure')
        jobs = [job('QAOps Integration Tests', 'failure')]
        self.assertEqual(weekly.classify('failure', record, jobs, TARGET, 'qaops', SHA), 'incomplete')
        record['qaops_test_failure'] = True
        self.assertEqual(weekly.classify('failure', record, jobs, TARGET, 'qaops', SHA), 'failed')
        self.assertEqual(weekly.classify('cancelled', record, jobs, TARGET, 'qaops', SHA), 'incomplete')

    def test_failed_legacy_suite_requires_deployment_and_trx_evidence(self):
        deploy = job(f'Legacy Integration Tests / Deploy to {TARGET}', 'success')
        suite = job('Legacy Integration Tests / Integration Test', 'failure',
                    ('Run Integration Tests', 'failure'), ('Confirm failed regression tests in TRX', 'success'))
        jobs = [job('QAOps Integration Tests', 'skipped'), deploy, suite]
        record = gate('legacy', 'failure')
        self.assertEqual(weekly.classify('failure', record, jobs, TARGET, 'legacy', SHA), 'failed')
        self.assertEqual(weekly.classify('failure', record, jobs + [job('Unit Tests', 'timed_out')],
                                         TARGET, 'legacy', SHA), 'incomplete')
        self.assertEqual(weekly.classify('failure', record, [deploy, suite], TARGET, 'legacy', SHA), 'incomplete')
        suite['steps'][-1]['conclusion'] = 'failure'  # Test host failed without recording a failed test.
        self.assertEqual(weekly.classify('failure', record, jobs, TARGET, 'legacy', SHA), 'incomplete')
        deploy['conclusion'] = 'failure'  # Remote deployment was not confirmed.
        self.assertEqual(weekly.classify('failure', record, jobs, TARGET, 'legacy', SHA), 'incomplete')

    def test_failed_prerequisite_does_not_retry_the_regression(self):
        jobs = [job('QAOps Integration Tests', 'skipped'), job('Legacy Integration Tests', 'skipped')]
        self.assertEqual(weekly.classify('failure', {}, jobs, TARGET, 'legacy', SHA), 'incomplete')

    def test_skipped_or_failed_volatile_deployment_is_incomplete(self):
        for step_outcome in ('skipped', 'failure'):
            with self.subTest(step_outcome=step_outcome):
                deploy = job(f'Legacy Integration Tests / Deploy to {TARGET}', 'failure',
                             ('Volatile upload and deploy regression package', step_outcome))
                jobs = [job('QAOps Integration Tests', 'skipped'), deploy]
                self.assertEqual(weekly.classify('failure', gate('legacy', 'failure'), jobs, TARGET, 'legacy', SHA),
                                 'incomplete')


@patch.dict(os.environ, REPO_ENV)
class RetryTests(unittest.TestCase):
    @patch.object(weekly.time, 'sleep')
    @patch.object(weekly, 'gate_record', return_value=gate('legacy', 'success'))
    @patch.object(weekly, 'api')
    def test_full_rerun_of_only_this_child_waits_past_stale_attempt_one(self, api, record, sleep):
        first = {'status': 'completed', 'run_attempt': 1, 'conclusion': 'failure'}
        retry = {'status': 'completed', 'run_attempt': 2, 'conclusion': 'success'}
        jobs = [job('Integration Tests', 'success', attempt=2), job(f'Legacy Integration Tests / Deploy to {TARGET}', 'success', attempt=2)]
        api.side_effect = [first, None, first, retry, [{'jobs': jobs}]]
        self.assertEqual(weekly.observe(123, 2, TARGET, 'legacy', SHA), 'passed')
        path = 'actions/runs/123'
        self.assertEqual(api.call_args_list, [call(path), call(path + '/rerun', post={}), call(path), call(path),
                                              call(path + '/attempts/2/jobs?per_page=100', paginate=True)])
        record.assert_called_once_with(123, 2)
        sleep.assert_called_once()

    @patch.object(weekly, 'gate_record', return_value=gate('legacy', 'success'))
    @patch.object(weekly, 'api')
    def test_partial_rerun_cannot_pass_with_an_earlier_deployment(self, api, record):
        retry = {'status': 'completed', 'run_attempt': 2, 'conclusion': 'success'}
        jobs = [job('Integration Tests', 'success', attempt=2), job(f'Legacy Integration Tests / Deploy to {TARGET}', 'success', attempt=1)]
        api.side_effect = [retry, retry, [{'jobs': jobs}]]
        self.assertEqual(weekly.observe(123, 2, TARGET, 'legacy', SHA), 'incomplete')

    @patch.object(weekly, 'gate_record', side_effect=RuntimeError('missing artifact'))
    @patch.object(weekly, 'api')
    def test_missing_gate_evidence_leaves_the_attempt_incomplete(self, api, record):
        jobs = [job('Integration Tests', 'failure'), job('QAOps Integration Tests', 'skipped'),
                job(f'Legacy Integration Tests / Deploy to {TARGET}', 'success')]
        api.side_effect = [{'status': 'completed', 'run_attempt': 1, 'conclusion': 'failure'}, [{'jobs': jobs}]]
        self.assertEqual(weekly.observe(123, 1, TARGET, 'legacy', SHA), 'incomplete')

    @patch.object(weekly, 'api')
    def test_existing_retry_is_observed_without_a_third_attempt(self, api):
        retry = {'status': 'completed', 'run_attempt': 2, 'conclusion': 'timed_out'}
        api.side_effect = [retry, retry]
        self.assertEqual(weekly.observe(123, 2, TARGET, 'qaops', SHA), 'incomplete')
        self.assertEqual(api.call_args_list, [call('actions/runs/123'), call('actions/runs/123')])

    @patch.object(weekly, 'gate_record', return_value=gate('qaops', 'success'))
    @patch.object(weekly, 'api')
    def test_lost_rerun_response_is_reconciled_without_replaying_the_post(self, api, record):
        first = {'status': 'completed', 'run_attempt': 1, 'conclusion': 'failure'}
        retry = {'status': 'completed', 'run_attempt': 2, 'conclusion': 'success'}
        jobs = [job('Integration Tests', 'success', attempt=2), job('QAOps Integration Tests', 'success', attempt=2)]
        api.side_effect = [first, RuntimeError('response lost'), retry, retry, [{'jobs': jobs}]]
        self.assertEqual(weekly.observe(123, 2, TARGET, 'qaops', SHA), 'passed')
        posts = [request for request in api.call_args_list if 'post' in request.kwargs]
        self.assertEqual(posts, [call('actions/runs/123/rerun', post={})])


@patch.dict(os.environ, REPO_ENV)
class SummaryTests(unittest.TestCase):
    def test_each_case_needs_a_confirmed_retry_at_its_pinned_sha_to_recover(self):
        for name in ('rt_qaops', 'rt_legacy', 'rc_qaops'):
            with self.subTest(case=name):
                cases = passing_weekly_cases()
                outputs = cases[name]['outputs']
                outputs.update(first='failed', second='passed')
                report = io.StringIO()
                self.assertTrue(weekly.summarize(cases, report))
                self.assertIn('passed on retry', report.getvalue())
                self.assertIn(f"/actions/runs/{outputs['run_id']}/attempts/2", report.getvalue())
                self.assertEqual(report.getvalue().count('/attempts/'), 4)
                for second in ('failed', 'incomplete', ''):
                    outputs['second'] = second
                    self.assertFalse(weekly.summarize(cases, io.StringIO()))
                outputs.update(second='passed', sha='b' * 40)
                self.assertFalse(weekly.summarize(cases, io.StringIO()))

    def test_both_weekly_triggers_require_three_cases_and_two_successful_pins(self):
        cases = passing_weekly_cases()
        for event in ('schedule', 'workflow_dispatch'):
            with self.subTest(event=event), patch.dict(os.environ, GITHUB_EVENT_NAME=event):
                report = io.StringIO()
                self.assertTrue(weekly.summarize(cases, report))
                self.assertIn('| MediaOps RC | legacy | - | - | not scheduled |', report.getvalue())
                self.assertEqual(report.getvalue().count('/attempts/1'), 3)
                self.assertFalse(weekly.summarize(cases | {'rc_legacy': cases['rt_legacy']}, io.StringIO()))
        for name, case in cases.items():
            with self.subTest(job=name):
                self.assertFalse(weekly.summarize(cases | {name: case | {'result': 'skipped'}}, io.StringIO()))
        cases['rc_source']['outputs']['sha'] = 'b' * 40
        self.assertFalse(weekly.summarize(cases, io.StringIO()))

    def test_passing_rt_legacy_does_not_hide_failed_or_unconfirmed_qaops(self):
        cases = passing_weekly_cases()
        qaops = cases['rt_qaops']['outputs']
        for case, verdict in (({'result': 'success', 'outputs': dict(qaops, first='failed', second='failed')}, 'failed'),
                              ({'result': 'success', 'outputs': dict(qaops, first='incomplete')}, 'incomplete'),
                              ({'result': 'failure'}, 'incomplete')):
            with self.subTest(case=case):
                report = io.StringIO()
                self.assertFalse(weekly.summarize(cases | {'rt_qaops': case}, report))
                rows = [line for line in report.getvalue().splitlines() if line.startswith('| MediaOps RT |')]
                self.assertEqual(len(rows), 2)
                self.assertIn('| qaops |', rows[0])
                self.assertTrue(rows[0].endswith(f'| {verdict} |'))
                self.assertIn('| legacy |', rows[1])
                self.assertTrue(rows[1].endswith('| passed |'))
