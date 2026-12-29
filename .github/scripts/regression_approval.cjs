module.exports = async function hasRegressionApproval(github, context) {
  const { owner, repo } = context.repo;
  const eventPr = context.payload.pull_request;
  const params = { owner, repo, pull_number: eventPr.number };
  const { data: pr } = await github.rest.pulls.get(params);

  if (pr.state !== 'open' || pr.draft || pr.head.repo?.full_name !== `${owner}/${repo}` ||
      pr.base.ref !== eventPr.base.ref) {
    return false;
  }

  if (context.eventName === 'pull_request_review') {
    if (pr.head.sha !== eventPr.head.sha) {
      return false;
    }

    const { data: review } = await github.rest.pulls.getReview({
      ...params, review_id: context.payload.review.id,
    });
    return review.state === 'APPROVED' && review.commit_id === pr.head.sha;
  }

  // Each push tests its own merge commit, even if a newer push lands while it waits.
  const reviews = await github.paginate(github.rest.pulls.listReviews, { ...params, per_page: 100 });
  const latestReviewStates = new Map();
  for (const review of reviews) {
    // GitHub returns reviews oldest first. Comments don't replace an approval or a request for changes.
    if (review.user && ['APPROVED', 'CHANGES_REQUESTED', 'DISMISSED'].includes(review.state)) {
      latestReviewStates.set(review.user.id, review.state);
    }
  }
  return [...latestReviewStates.values()].includes('APPROVED');
};
