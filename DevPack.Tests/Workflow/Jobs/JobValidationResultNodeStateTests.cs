namespace RT_MediaOps.Plan.Workflow.Jobs
{
	using System;
	using System.Linq;

	using Microsoft.VisualStudio.TestTools.UnitTesting;

	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;

	/// <summary>
	/// Tests for the error state of the resource nodes that <see cref="JobValidationResult"/> writes onto a job when a node
	/// is flagged for more than one reason.
	/// </summary>
	[TestClass]
	public sealed class JobValidationResultNodeStateTests
	{
		[TestMethod]
		public void SyncToJob_QuarantinedAndElementUnavailable_KeepsTheFlagUntilBothAreResolved()
		{
			var job = CreateJobWithOneResourceNode(out var node);

			Assert.IsTrue(Sync(job, quarantined: true, elementUnavailable: true));
			Assert.IsTrue(node.HasError);

			Sync(job, quarantined: false, elementUnavailable: true);
			Assert.IsTrue(node.HasError, "Expected the flag to stay while the element is still unavailable.");

			Sync(job, quarantined: true, elementUnavailable: false);
			Assert.IsTrue(node.HasError, "Expected the flag to stay while the node is still quarantined.");

			Assert.IsTrue(Sync(job, quarantined: false, elementUnavailable: false));
			Assert.IsFalse(node.HasError);
		}

		[TestMethod]
		public void ClearResolvedErrorsFromUpdate_QuarantinedAndElementUnavailable_KeepsTheFlagUntilBothAreResolved()
		{
			var job = CreateJobWithOneResourceNode(out var node);
			Sync(job, quarantined: true, elementUnavailable: true);

			ClearFromUpdate(job, quarantined: false, elementUnavailable: true);
			Assert.IsTrue(node.HasError, "Expected the flag to stay while the element is still unavailable.");

			ClearFromUpdate(job, quarantined: true, elementUnavailable: false);
			Assert.IsTrue(node.HasError, "Expected the flag to stay while the node is still quarantined.");

			ClearFromUpdate(job, quarantined: false, elementUnavailable: false);
			Assert.IsFalse(node.HasError);
		}

		private static Job CreateJobWithOneResourceNode(out JobResourceNode node)
		{
			var job = new Job { Name = "Job" };
			node = new JobResourceNode(Guid.NewGuid(), Guid.NewGuid());
			job.NodeGraph.Add(node);
			return job;
		}

		private static bool Sync(Job job, bool quarantined, bool elementUnavailable)
		{
			return CreateResult(job, quarantined, elementUnavailable).SyncToJob();
		}

		private static bool ClearFromUpdate(Job job, bool quarantined, bool elementUnavailable)
		{
			return CreateResult(job, quarantined, elementUnavailable).ClearResolvedErrorsFromUpdate();
		}

		private static JobValidationResult CreateResult(Job job, bool quarantined, bool elementUnavailable)
		{
			var result = new JobValidationResult(job);
			var nodeId = job.NodeGraph.Nodes.Single().Id;
			if (quarantined)
			{
				result.AddQuarantinedNodeId(nodeId);
			}

			if (elementUnavailable)
			{
				result.AddElementUnavailableNodeId(nodeId);
			}

			return result;
		}
	}
}
