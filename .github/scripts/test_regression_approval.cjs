const assert = require('node:assert/strict');
const test = require('node:test');
const hasRegressionApproval = require('./regression_approval.cjs');

const approval = { id: 1, user: { id: 2 }, state: 'APPROVED', commit_id: 'approved-head' };
const headRepo = { full_name: 'example/plan' };

function checkApproval({ eventName = 'pull_request', eventHead = 'first-push', live = {}, reviews = [] } = {}) {
  const base = { ref: 'main' };
  const context = {
    eventName,
    repo: { owner: 'example', repo: 'plan' },
    payload: {
      pull_request: { number: 42, base, head: { sha: eventHead, repo: headRepo } },
      review: eventName === 'pull_request_review' ? { id: approval.id } : undefined,
    },
  };
  const pr = { state: 'open', draft: false, base, head: { sha: 'second-push', repo: headRepo }, ...live };
  const github = {
    rest: {
      pulls: {
        get: async () => ({ data: pr }),
        getReview: async ({ review_id }) => ({ data: reviews.find(review => review.id === review_id) }),
        listReviews: async () => ({ data: reviews }),
      },
    },
    paginate: async (method, params) => (await method(params)).data,
  };
  return hasRegressionApproval(github, context);
}

test('a submitted approval must still cover the live head', async () => {
  const event = { eventName: 'pull_request_review', eventHead: approval.commit_id, reviews: [approval] };
  const live = { head: { sha: approval.commit_id, repo: headRepo } };
  assert.equal(await checkApproval({ ...event, live }), true);
  assert.equal(await checkApproval(event), false);
  assert.equal(await checkApproval({ ...event, live, reviews: [{ ...approval, state: 'DISMISSED' }] }), false);
});

test('consecutive pushes reuse an active approval, even with a newer head and a later comment', async () => {
  const reviews = [approval, { ...approval, id: 3, state: 'COMMENTED' }];
  assert.equal(await checkApproval({ eventHead: 'first-push', reviews }), true);
  assert.equal(await checkApproval({ eventHead: 'second-push', reviews }), true);
});

test('a push needs an approval that has not been dismissed or superseded', async () => {
  assert.equal(await checkApproval(), false);
  assert.equal(await checkApproval({ reviews: [{ ...approval, state: 'DISMISSED' }] }), false);
  const reviews = [approval, { ...approval, id: 3, state: 'CHANGES_REQUESTED' }];
  assert.equal(await checkApproval({ reviews }), false);
  assert.equal(await checkApproval({ reviews: [...reviews, { ...approval, id: 4, user: { id: 5 } }] }), true);
});

test('an active approval does not qualify a draft, closed, forked, or retargeted PR', async () => {
  for (const live of [
    { draft: true },
    { state: 'closed' },
    { head: { sha: 'second-push', repo: { full_name: 'fork/plan' } } },
    { base: { ref: '2.0.X' } },
  ]) {
    assert.equal(await checkApproval({ live, reviews: [approval] }), false);
  }
});
