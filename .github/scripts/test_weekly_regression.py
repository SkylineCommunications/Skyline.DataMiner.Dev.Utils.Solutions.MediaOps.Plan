import io
import os
import unittest
from unittest.mock import call, patch

import weekly_regression as weekly


SHA = 'a' * 40
TARGET = 'MediaOps RC'
REPO_ENV = {'GITHUB_SERVER_URL': 'https://github.com', 'GITHUB_REPOSITORY': 'owner/plan',
            'GITHUB_EVENT_NAME': 'workflow_dispatch'}


def gate(backend, result):
    record = dict(target=TARGET, sha=SHA, backend=backend, gate=result, legacy='skipped', qaops='skipped')
    record[backend] = result
    return record


def job(name, conclusion, *steps, attempt=1):
    return {'name': name, 'conclusion': conclusion, 'run_attempt': attempt,
            'steps': [dict(name=n, conclusion=c) for n, c in steps]}


def passing_weekly_cases():
    cases = {}
    for run_id, name in enumerate(('rt_legacy', 'rt_qaops', 'rc_legacy', 'rc_qaops'), 1):
        branch = 'main' if name.startswith('rt_') else '2.0.X'
        outputs = {'first': 'passed', 'branch': branch, 'sha': SHA, 'run_id': str(run_id)}
        cases[name] = {'result': 'success', 'outputs': outputs}
    return cases


@patch.dict(os.environ, REPO_ENV)
class DispatchTests(unittest.TestCase):
    @patch.object(weekly, 'output')
    @patch.object(weekly, 'api')
    def test_numeric_rc_is_resolved_once_and_both_backends_receive_its_sha(self, api, output):
        def branch(name, sha):
            return {'name': name, 'commit': {'sha': sha}}

        api.side_effect = [
            [[branch('2.9.X', 'b' * 40), branch('backup_9.0.X', 'c' * 40)], [branch('2.10.X', SHA)]],
            {'workflow_run_id': 123}, {'workflow_run_id': 124},
        ]
        weekly.dispatch(TARGET, 'legacy', '', '')
        weekly.dispatch(TARGET, 'qaops', '2.10.X', SHA)
        self.assertEqual(api.call_args_list, [
            call('branches?per_page=100', paginate=True),
            call('actions/workflows/Plan-CICD.yml/dispatches', post={
                'ref': '2.10.X', 'inputs': {'target_env': TARGET, 'use_qaops': 'false', 'source_sha': SHA}}),
            call('actions/workflows/Plan-CICD.yml/dispatches', post={
                'ref': '2.10.X', 'inputs': {'target_env': TARGET, 'use_qaops': 'true', 'source_sha': SHA}}),
        ])
        self.assertIn(call('run_id', 123), output.call_args_list)
        self.assertIn(call('run_id', 124), output.call_args_list)

    @patch.dict(os.environ, GITHUB_EVENT_NAME='schedule')
    @patch.object(weekly, 'output')
    @patch.object(weekly, 'api')
    def test_scheduled_rc_pins_the_release_in_qaops_without_dispatching_legacy(self, api, output):
        with self.assertRaisesRegex(ValueError, 'Unexpected weekly case'):
            weekly.dispatch(TARGET, 'legacy', '', '')
        api.assert_not_called()

        release = {'name': '2.10.X', 'commit': {'sha': SHA}}
        api.side_effect = [[[release]], {'workflow_run_id': 123}]
        weekly.dispatch(TARGET, 'qaops', '', '')
        self.assertEqual(api.call_args_list, [
            call('branches?per_page=100', paginate=True),
            call('actions/workflows/Plan-CICD.yml/dispatches', post={
                'ref': '2.10.X', 'inputs': {'target_env': TARGET, 'use_qaops': 'true', 'source_sha': SHA}}),
        ])
        self.assertEqual(output.call_args_list, [call('branch', '2.10.X'), call('sha', SHA), call('run_id', 123)])

    @patch.object(weekly, 'api')
    def test_qaops_requires_the_legacy_pin_when_both_backends_run(self, api):
        for event, target in (('schedule', 'MediaOps RT'), ('workflow_dispatch', TARGET)):
            with self.subTest(event=event, target=target), patch.dict(os.environ, GITHUB_EVENT_NAME=event):
                with self.assertRaisesRegex(ValueError, 'branch and full source SHA'):
                    weekly.dispatch(target, 'qaops', '', '')
        api.assert_not_called()

    @patch.object(weekly, 'api', side_effect=[[], {'name': 'main', 'commit': {'sha': SHA}}])
    def test_no_rc_does_not_prevent_resolving_rt(self, api):
        with self.assertRaisesRegex(ValueError, 'No numeric'):
            weekly.target_source(TARGET)
        self.assertEqual(weekly.target_source('MediaOps RT'), ('main', SHA))

    @patch.object(weekly, 'output')
    @patch.object(weekly, 'api', return_value=None)
    def test_dispatch_without_run_id_is_not_replayed(self, api, output):
        with self.assertRaisesRegex(RuntimeError, 'no workflow run ID'):
            weekly.dispatch(TARGET, 'qaops', '2.0.X', SHA)
        api.assert_called_once()
        self.assertNotIn(call('run_id', None), output.call_args_list)


class RegressionResultTests(unittest.TestCase):
    def test_green_child_requires_matching_source_backend_target_and_executed_gate(self):
        record = gate('qaops', 'success')
        jobs = [job('QAOps Integration Tests', 'success')]
        self.assertEqual(weekly.classify('success', record, jobs, TARGET, 'qaops', SHA)[0], 'passed')
        for change in ({'sha': 'b' * 40}, {'target': 'MediaOps RT'}, {'backend': 'legacy'},
                       {'gate': 'skipped'}, {'qaops': 'skipped'}, {'legacy': 'success'}):
            with self.subTest(change=change):
                self.assertEqual(weekly.classify('success', record | change, jobs, TARGET, 'qaops', SHA)[0], 'incomplete')

    def test_pinned_qaops_cli_distinguishes_test_execution_from_setup_and_timeouts(self):
        execution = 'pipeline_ExecuteMediaOpsPlanIntegrationTests - Ok [QAOPS_RESULT_ID=123]'
        runner_error = 'pipeline_ExecuteMediaOpsPlanIntegrationTests - Fail: Exception during MediaOps Plan integration test execution.'
        passing = 'HappyPathCrud_ElementLink - Ok [QAOPS_RESULT_ID=456]'
        failing = 'HappyPathCrud_ElementLink - Fail: Assert.IsTrue failed.'
        pipeline_error = 'PowerShell Failure - Fail: error in the package pipeline'
        phase_error = 'General Phase Failure - Fail: Failure during installation of dependencies'
        for status, rows, expected in (
            ('OK', [passing, execution], 'passed'), ('TESTSFAILED', [failing, execution], 'failed'),
            ('TESTSFAILED', [pipeline_error], 'incomplete'), ('TESTSFAILED', [passing, execution, pipeline_error], 'incomplete'),
            ('TESTSFAILED', [phase_error], 'incomplete'), ('TESTSFAILED', [passing, execution, phase_error], 'incomplete'),
            ('TESTSFAILED', [failing], 'incomplete'), ('TESTSFAILED', [failing, runner_error], 'incomplete'),
            ('TESTSFAILED', [failing, execution, runner_error], 'incomplete'),
            ('OK', [execution], 'incomplete'), ('OK', [failing, execution], 'incomplete'),
            ('FAIL', [failing, execution], 'incomplete'), ('TIMEOUT', [failing, execution], 'incomplete'),
            ('CANCELLED', [failing, execution], 'incomplete'),
        ):
            with self.subTest(status=status, rows=rows):
                self.assertEqual(weekly.qaops_outcome({'STATUS': status, 'LOG_LINES': rows}), expected)

    def test_qaops_retries_only_a_confirmed_terminal_test_failure(self):
        record = gate('qaops', 'failure')
        jobs = [job('QAOps Integration Tests', 'failure')]
        self.assertEqual(weekly.classify('failure', record, jobs, TARGET, 'qaops', SHA), ('incomplete', False))
        record['qaops_test_failure'] = True
        self.assertEqual(weekly.classify('failure', record, jobs, TARGET, 'qaops', SHA), ('failed', True))
        self.assertEqual(weekly.classify('cancelled', record, jobs, TARGET, 'qaops', SHA), ('incomplete', False))

    def test_failed_legacy_suite_requires_deployment_and_trx_evidence(self):
        deploy = job('Legacy Integration Tests / Deploy to MediaOps RC', 'success')
        suite = job('Legacy Integration Tests / Integration Test', 'failure',
                    ('Run Integration Tests', 'failure'), ('Confirm failed regression tests in TRX', 'success'))
        jobs = [job('QAOps Integration Tests', 'skipped'), deploy, suite]
        record = gate('legacy', 'failure')
        self.assertEqual(weekly.classify('failure', record, jobs, TARGET, 'legacy', SHA), ('failed', True))
        suite['steps'][-1]['conclusion'] = 'failure'  # Test host failed without recording a failed test.
        self.assertEqual(weekly.classify('failure', record, jobs, TARGET, 'legacy', SHA), ('incomplete', True))
        deploy['conclusion'] = 'failure'  # Remote deployment was not confirmed.
        self.assertEqual(weekly.classify('failure', record, jobs, TARGET, 'legacy', SHA), ('incomplete', False))

    def test_failed_prerequisite_can_release_the_target_without_retry(self):
        jobs = [job('QAOps Integration Tests', 'skipped'), job('Legacy Integration Tests', 'skipped')]
        self.assertEqual(weekly.classify('failure', {}, jobs, TARGET, 'legacy', SHA), ('incomplete', True))

    def test_skipped_volatile_deployment_leaves_the_target_ready_but_a_failed_one_does_not(self):
        for step_outcome, ready in (('skipped', True), ('failure', False)):
            with self.subTest(step_outcome=step_outcome):
                deploy = job('Legacy Integration Tests / Deploy to MediaOps RC', 'failure',
                             ('Volatile upload and deploy regression package', step_outcome))
                jobs = [job('QAOps Integration Tests', 'skipped'), deploy]
                self.assertEqual(weekly.classify('failure', gate('legacy', 'failure'), jobs, TARGET, 'legacy', SHA),
                                 ('incomplete', ready))


@patch.dict(os.environ, REPO_ENV)
class RetryTests(unittest.TestCase):
    @patch.object(weekly.time, 'sleep')
    @patch.object(weekly, 'gate_record', return_value=gate('legacy', 'success'))
    @patch.object(weekly, 'api')
    def test_full_rerun_of_only_this_child_waits_past_stale_attempt_one(self, api, record, sleep):
        first = {'status': 'completed', 'run_attempt': 1, 'conclusion': 'failure'}
        retry = {'status': 'completed', 'run_attempt': 2, 'conclusion': 'success'}
        jobs = [job('Integration Tests', 'success', attempt=2), job('Legacy Integration Tests / Deploy to MediaOps RC', 'success', attempt=2)]
        api.side_effect = [first, None, first, retry, [{'jobs': jobs}]]
        self.assertEqual(weekly.observe(123, 2, TARGET, 'legacy', SHA), ('passed', True))
        path = 'actions/runs/123'
        self.assertEqual(api.call_args_list, [call(path), call(path + '/rerun', post={}), call(path), call(path),
                                              call(path + '/attempts/2/jobs?per_page=100', paginate=True)])
        record.assert_called_once_with(123, 2)
        sleep.assert_called_once()

    @patch.object(weekly, 'gate_record', return_value=gate('legacy', 'success'))
    @patch.object(weekly, 'api')
    def test_partial_rerun_cannot_pass_with_an_earlier_deployment(self, api, record):
        retry = {'status': 'completed', 'run_attempt': 2, 'conclusion': 'success'}
        jobs = [job('Integration Tests', 'success', attempt=2), job('Legacy Integration Tests / Deploy to MediaOps RC', 'success', attempt=1)]
        api.side_effect = [retry, retry, [{'jobs': jobs}]]
        self.assertEqual(weekly.observe(123, 2, TARGET, 'legacy', SHA), ('incomplete', False))

    @patch.object(weekly, 'gate_record', side_effect=RuntimeError('missing artifact'))
    @patch.object(weekly, 'api')
    def test_missing_gate_evidence_keeps_weekly_red_without_blocking_an_idle_target(self, api, record):
        jobs = [job('Integration Tests', 'failure'), job('QAOps Integration Tests', 'skipped'),
                job('Legacy Integration Tests / Deploy to MediaOps RC', 'success')]
        api.side_effect = [{'status': 'completed', 'run_attempt': 1, 'conclusion': 'failure'}, [{'jobs': jobs}]]
        self.assertEqual(weekly.observe(123, 1, TARGET, 'legacy', SHA), ('incomplete', True))

    @patch.object(weekly, 'api')
    def test_existing_retry_is_observed_without_a_third_attempt(self, api):
        retry = {'status': 'completed', 'run_attempt': 2, 'conclusion': 'timed_out'}
        api.side_effect = [retry, retry]
        self.assertEqual(weekly.observe(123, 2, TARGET, 'qaops', SHA), ('incomplete', False))
        self.assertEqual(api.call_args_list, [call('actions/runs/123'), call('actions/runs/123')])

    @patch.object(weekly, 'gate_record', return_value=gate('qaops', 'success'))
    @patch.object(weekly, 'api')
    def test_lost_rerun_response_is_reconciled_without_replaying_the_post(self, api, record):
        first = {'status': 'completed', 'run_attempt': 1, 'conclusion': 'failure'}
        retry = {'status': 'completed', 'run_attempt': 2, 'conclusion': 'success'}
        jobs = [job('Integration Tests', 'success', attempt=2), job('QAOps Integration Tests', 'success', attempt=2)]
        api.side_effect = [first, RuntimeError('response lost'), retry, retry, [{'jobs': jobs}]]
        self.assertEqual(weekly.observe(123, 2, TARGET, 'qaops', SHA), ('passed', True))
        posts = [request for request in api.call_args_list if 'post' in request.kwargs]
        self.assertEqual(posts, [call('actions/runs/123/rerun', post={})])

    def test_weekly_gate_reports_recovery_and_never_treats_missing_evidence_as_a_pass(self):
        cases = passing_weekly_cases()
        self.assertTrue(weekly.summarize(cases, io.StringIO()))
        cases['rt_qaops']['outputs']['sha'] = 'b' * 40
        self.assertFalse(weekly.summarize(cases, io.StringIO()))
        cases['rt_qaops']['outputs']['sha'] = SHA
        cases['rc_legacy']['outputs'].update(first='failed', second='passed')
        report = io.StringIO()
        self.assertTrue(weekly.summarize(cases, report))
        self.assertIn('passed on retry', report.getvalue())
        self.assertIn('/actions/runs/3/attempts/2', report.getvalue())
        self.assertEqual(report.getvalue().count('/attempts/'), 5)
        for second in ('failed', 'incomplete', ''):
            cases['rc_legacy']['outputs']['second'] = second
            self.assertFalse(weekly.summarize(cases, io.StringIO()))
        cases['rc_legacy'] = {'result': 'skipped'}
        self.assertFalse(weekly.summarize(cases, io.StringIO()))
        cases['rc_legacy'] = {'result': 'failure'}
        cases['rc_qaops'] = {'result': 'skipped'}
        self.assertFalse(weekly.summarize(cases, io.StringIO()))

    @patch.dict(os.environ, GITHUB_EVENT_NAME='schedule')
    def test_scheduled_gate_exempts_only_the_skipped_rc_legacy_case(self):
        cases = passing_weekly_cases()
        self.assertFalse(weekly.summarize(cases, io.StringIO()))  # RC legacy unexpectedly ran.
        cases['rc_legacy'] = {'result': 'skipped'}
        report = io.StringIO()
        self.assertTrue(weekly.summarize(cases, report))
        self.assertIn('| MediaOps RC | legacy | - | - | not scheduled |', report.getvalue())
        self.assertEqual(report.getvalue().count('/attempts/1'), 3)
        for name in ('rt_legacy', 'rt_qaops', 'rc_qaops'):
            with self.subTest(case=name):
                self.assertFalse(weekly.summarize(cases | {name: {'result': 'skipped'}}, io.StringIO()))

        qaops = cases['rc_qaops']['outputs']
        qaops.update(first='failed', second='failed')
        self.assertFalse(weekly.summarize(cases, io.StringIO()))
        qaops['second'] = 'passed'
        self.assertTrue(weekly.summarize(cases, io.StringIO()))
        del qaops['sha']
        self.assertFalse(weekly.summarize(cases, io.StringIO()))
