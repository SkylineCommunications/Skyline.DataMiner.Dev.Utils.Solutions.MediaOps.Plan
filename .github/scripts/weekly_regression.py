"""Dispatch, observe and report the branch-specific Plan CICD regressions."""

import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time


def gh(args, *, body=None, read_only=True):
    # A lost response to a POST can mean GitHub already started the run. Never replay it.
    delays = (0, 5, 15) if read_only else (0,)
    for delay in delays:
        if delay:
            time.sleep(delay)
        try:
            result = subprocess.run(
                ['gh', *args], input=body, capture_output=True, text=True, encoding='utf-8',
                check=True, timeout=60,
            )
            return result.stdout.strip()
        except (subprocess.CalledProcessError, subprocess.TimeoutExpired) as error:
            message = error.stderr or str(error)
            print(message, file=sys.stderr, flush=True)
    raise RuntimeError(f'GitHub request failed: {args[0]} {args[1]}')


def api(path, *, post=None, paginate=False):
    args = ['api', f'repos/{os.environ["GITHUB_REPOSITORY"]}/{path}', '-H', 'X-GitHub-Api-Version: 2026-03-10']
    if paginate:
        args += ['--paginate', '--slurp']
    if post is not None:
        args += ['--method', 'POST', '--input', '-']
    text = gh(args, body=json.dumps(post) if post is not None else None, read_only=post is None)
    return json.loads(text) if text else None


def output(name, value):
    with open(os.environ['GITHUB_OUTPUT'], 'a', encoding='utf-8') as stream:
        print(f'{name}={value}', file=stream)


def run_url(run_id):
    return f'{os.environ["GITHUB_SERVER_URL"]}/{os.environ["GITHUB_REPOSITORY"]}/actions/runs/{run_id}'


def target_source(target):
    if target == 'MediaOps RT':
        branch = api('branches/main')
    else:
        branches = [branch for page in api('branches?per_page=100', paginate=True) for branch in page
                    if re.fullmatch(r'[0-9]+\.[0-9]+\.X', branch['name'])]
        if not branches:
            raise ValueError('No numeric major.minor.X release branch found for MediaOps RC')
        branch = max(branches, key=lambda ref: tuple(map(int, ref['name'].split('.')[:2])))
    return branch['name'], branch['commit']['sha']


def weekly_backends(target):
    """Return the backends in run order. The first pins the target's branch and SHA."""
    if target == 'MediaOps RC' and os.environ.get('GITHUB_EVENT_NAME') == 'schedule':
        return ('qaops',)
    return ('legacy', 'qaops')


def dispatch(target, backend, branch, sha):
    backends = weekly_backends(target)
    if target not in ('MediaOps RT', 'MediaOps RC') or backend not in backends:
        raise ValueError(f'Unexpected weekly case: {target} / {backend}')
    if backend == backends[0]:
        branch, sha = target_source(target)
    if not branch or not re.fullmatch(r'[0-9a-f]{40}', sha):
        raise ValueError('A regression needs the branch and full source SHA selected for its target')
    output('branch', branch)
    output('sha', sha)
    print(f'Dispatching {target} / {backend} on {branch} at {sha}', flush=True)
    response = api('actions/workflows/Plan-CICD.yml/dispatches', post={
        'ref': branch,
        'inputs': {'target_env': target, 'use_qaops': 'true' if backend == 'qaops' else 'false', 'source_sha': sha},
    })
    run_id = (response or {}).get('workflow_run_id')
    if not isinstance(run_id, int) or run_id <= 0:
        raise RuntimeError('Dispatch returned no workflow run ID; check Actions before dispatching again')
    output('run_id', run_id)
    print(run_url(run_id), flush=True)


def wait_for_attempt(path, attempt):
    deadline = time.monotonic() + 345 * 60  # Leave time in the six-hour hosted job to collect the verdict.
    previous = None
    while time.monotonic() < deadline:
        run = api(path)
        current = run['run_attempt'], run['status']
        if current != previous:
            print(f'Child attempt {current[0]}: {current[1]}', flush=True)
            previous = current
        if run['run_attempt'] > attempt:
            raise RuntimeError('The child was rerun independently; its target state is unconfirmed')
        if run['run_attempt'] == attempt and run['status'] == 'completed':
            return run['conclusion']
        time.sleep(45)
    raise TimeoutError('Timed out waiting for the child; no further regression will be submitted on this target')


def gate_record(run_id, attempt):
    with tempfile.TemporaryDirectory() as directory:
        gh(['run', 'download', str(run_id), '--repo', os.environ['GITHUB_REPOSITORY'],
            '--name', f'weekly-result-{attempt}', '--dir', directory])
        return json.loads((Path(directory) / 'weekly-result.json').read_text(encoding='utf-8'))


def qaops_outcome(result):
    # CLI 3.0.6 also reports TESTSFAILED for setup failures. The DevPack package publishes
    # individual MSTest outcomes and a separate row when the test assembly finishes.
    execution = set()
    tests = set()
    for line in result.get('LOG_LINES', []):
        match = re.match(r'^(.+?) - (Ok|Fail)\b', line)
        if not match:
            continue
        name, outcome = match.groups()
        if name == 'pipeline_ExecuteMediaOpsPlanIntegrationTests':
            execution.add(outcome)
        elif not name.startswith('pipeline_') and name not in ('PowerShell Failure', 'General Phase Failure'):
            tests.add(outcome)
    if execution != {'Ok'}:  # Individual test results can be published before the runner fails.
        return 'incomplete'
    if result.get('STATUS') == 'OK' and tests == {'Ok'}:
        return 'passed'
    if result.get('STATUS') == 'TESTSFAILED' and 'Fail' in tests:
        return 'failed'
    return 'incomplete'


def legacy_target_ready(jobs, deploy):
    if jobs.get('QAOps Integration Tests', {}).get('conclusion') != 'skipped':
        return False
    if jobs.get('Legacy Integration Tests', {}).get('conclusion') == 'skipped':
        return True  # A CI prerequisite failed before touching the target.
    if any(job['conclusion'] not in ('success', 'failure', 'skipped') for job in jobs.values()):
        return False
    return deploy.get('conclusion') == 'success' or any(
        step['name'] == 'Volatile upload and deploy regression package' and step['conclusion'] == 'skipped'
        for step in deploy.get('steps', [])
    )


def classify(conclusion, record, jobs, target, backend, sha):
    by_name = {job['name']: job for job in jobs}
    deploy = by_name.get(f'Legacy Integration Tests / Deploy to {target}', {})
    ready = backend == 'legacy' and conclusion in ('success', 'failure') and legacy_target_ready(by_name, deploy)
    if (record.get('target'), record.get('backend'), record.get('sha')) != (target, backend, sha):
        return 'incomplete', ready
    unused = 'legacy' if backend == 'qaops' else 'qaops'
    if record.get(unused) != 'skipped':
        return 'incomplete', False
    # A manual partial rerun can reuse a previous deployment or backend result. Only credit work in this attempt.
    if backend == 'legacy' and deploy.get('conclusion') != 'success':
        return 'incomplete', ready
    if backend == 'qaops' and by_name.get('QAOps Integration Tests', {}).get('conclusion') != record.get('qaops'):
        return 'incomplete', False
    if conclusion == record.get('gate') == record.get(backend) == 'success':
        return 'passed', True
    if conclusion == record.get('gate') == record.get(backend) == 'failure':
        if backend == 'qaops' and record.get('qaops_test_failure') is True:
            return 'failed', True
        if ready and any(
            step['name'] == 'Confirm failed regression tests in TRX' and step['conclusion'] == 'success'
            for job in jobs if job['name'].startswith('Legacy Integration Tests / ') and job['conclusion'] == 'failure'
            for step in job.get('steps', [])
        ):
            return 'failed', True
    return 'incomplete', ready


def observe(run_id, attempt, target, backend, sha):
    path = f'actions/runs/{run_id}'
    print(f'Watching {run_url(run_id)}/attempts/{attempt}', flush=True)
    if attempt == 2:
        current = api(path)
        if current['run_attempt'] == 1:
            if (current['status'], current['conclusion']) != ('completed', 'failure'):
                raise RuntimeError('Refusing to rerun a child which is not a completed failure')
            try:
                api(f'{path}/rerun', post={})  # Include legacy deployment under the target lock.
            except RuntimeError:
                # The POST may have succeeded. Resume an accepted retry without sending a second request.
                if api(path)['run_attempt'] != attempt:
                    raise

    conclusion = wait_for_attempt(path, attempt)
    if conclusion not in ('success', 'failure'):
        return 'incomplete', False
    pages = api(f'{path}/attempts/{attempt}/jobs?per_page=100', paginate=True)
    jobs = [job for page in pages for job in page['jobs'] if job.get('run_attempt') == attempt]
    gate = next((job for job in jobs if job['name'] == 'Integration Tests'), {})
    record = {}
    if gate.get('conclusion') in ('success', 'failure'):
        try:
            record = gate_record(run_id, attempt)
        except (RuntimeError, OSError, ValueError) as error:
            print(f'No usable integration gate result for attempt {attempt}: {error}', file=sys.stderr)
    return classify(conclusion, record, jobs, target, backend, sha)


def summarize(cases, stream):
    print('### Weekly regression results\n\n| Target | Backend | Branch / tested commit | Attempts | Result |', file=stream)
    print('|---|---|---|---|---|', file=stream)
    passed = True
    for target in ('rt', 'rc'):
        target_name = f'MediaOps {target.upper()}'
        backends = weekly_backends(target_name)
        source = cases[f'{target}_{backends[0]}'].get('outputs') or {}
        for backend in ('legacy', 'qaops'):
            case = cases[f'{target}_{backend}']
            values = case.get('outputs') or {}
            first, second = values.get('first'), values.get('second')
            status = 'incomplete'
            revision = (values.get('branch'), values.get('sha'))
            same_source = all(revision) and revision == (source.get('branch'), source.get('sha'))
            if backend not in backends:
                if case['result'] == 'skipped':
                    print(f'| {target_name} | {backend} | - | - | not scheduled |', file=stream)
                    continue
                status = 'unexpected run'
            elif case['result'] == 'success' and values.get('run_id') and same_source:
                if (first, second or '') == ('passed', ''):
                    status = 'passed'
                elif first == 'failed' and second in ('passed', 'failed'):
                    status = 'passed on retry' if second == 'passed' else 'failed'
            if status not in ('passed', 'passed on retry'):
                passed = False
            links = []
            if values.get('run_id'):
                url = run_url(values['run_id'])
                links.append(f'[1: {first or "unconfirmed"}]({url}/attempts/1)')
                if second:
                    links.append(f'[2: {second}]({url}/attempts/2)')
                elif first == 'failed':
                    links.append(f'[retry unconfirmed]({url})')
            branch = values.get('branch') or source.get('branch') or 'unresolved'
            sha = values.get('sha') or source.get('sha') or 'unknown'
            print(f'| {target_name} | {backend} | `{branch}` / `{sha}` | {", ".join(links) or "not started"} | {status} |', file=stream)
    return passed


def main(command):
    if command == 'qaops-result':
        path = Path(os.environ['RUNNER_TEMP']) / 'qaops-results.json'
        if not path.is_file():
            print('QAOps did not return a result file. Remote execution is unconfirmed.', file=sys.stderr)
            return 1
        result = json.loads(path.read_text(encoding='utf-8-sig'))
        outcome = qaops_outcome(result)
        print(f'QAOps regression: {outcome} ({result.get("STATUS")}); {result.get("BUILD_URL", "")}')
        output('completed_test_failure', 'true' if outcome == 'failed' else 'false')
        return 0 if outcome == 'passed' else 1
    if command == 'summary':
        with open(os.environ['GITHUB_STEP_SUMMARY'], 'a', encoding='utf-8') as stream:
            return 0 if summarize(json.loads(os.environ['CASES']), stream) else 1
    target, backend = os.environ['TARGET_ENV'], os.environ['BACKEND']
    if command == 'dispatch':
        dispatch(target, backend, os.environ['SOURCE_BRANCH'], os.environ['SOURCE_SHA'])
    else:
        attempt = {'first': 1, 'retry': 2}[command]
        outcome, ready = observe(int(os.environ['CHILD_RUN_ID']), attempt, target, backend, os.environ['SOURCE_SHA'])
        print(f'{target} / {backend}, attempt {attempt}: {outcome}', flush=True)
        output('outcome', outcome)
        output('ready', 'true' if ready else 'false')
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1]))
