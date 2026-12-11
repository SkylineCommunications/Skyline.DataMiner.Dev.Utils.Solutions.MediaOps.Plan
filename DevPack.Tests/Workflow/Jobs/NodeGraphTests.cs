namespace RT_MediaOps.Plan.Workflow.Jobs
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	using RT_MediaOps.Plan.Extensions;
	using RT_MediaOps.Plan.RegressionTests;

	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Net.ResourceManager.Objects;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;

	[TestClass]
	[TestCategory("IntegrationTest")]
	public sealed class NodeGraphTests : IDisposable
	{
		private readonly TestObjectCreator objectCreator;

		public NodeGraphTests()
		{
			objectCreator = new TestObjectCreator(TestContext);
		}

		private static IntegrationTestContext TestContext => TestContextManager.SharedTestContext;

		public void Dispose()
		{
			objectCreator.Dispose();
		}

		[TestMethod]
		public void NodeGraph_CreateJob_HappyPath_WithResourceAndPoolNodes()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};

			var resourceNode = new JobResourceNode(pool, resource);
			var poolNode = new JobResourcePoolNode(pool);

			job.NodeGraph
				.Add(resourceNode)
				.Add(poolNode)
				.Connect(resourceNode, poolNode);

			job = objectCreator.CreateJob(job);

			Assert.IsNotNull(job);
			Assert.AreEqual(2, job.NodeGraph.Nodes.Count);
			Assert.AreEqual(1, job.NodeGraph.Connections.Count);
		}

		[TestMethod]
		public void NodeGraph_Groups_SurviveStorageRoundTrip()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};

			var resourceNode = new JobResourceNode(pool, resource);
			var poolNode = new JobResourcePoolNode(pool);

			job.NodeGraph.Add(resourceNode).Add(poolNode);
			var groupA = job.NodeGraph.AddGroup("Group A");
			groupA.Add(resourceNode);
			var groupB = job.NodeGraph.AddGroup("Group B");
			groupB.Add(resourceNode).Add(poolNode);

			job = objectCreator.CreateJob(job);

			var stored = TestContext.Api.Jobs.Read(job.Id);

			Assert.AreEqual(2, stored.NodeGraph.Groups.Count);

			var storedResourceNode = stored.NodeGraph.Nodes.Single(node => node.Id == resourceNode.Id);
			var storedPoolNode = stored.NodeGraph.Nodes.Single(node => node.Id == poolNode.Id);

			CollectionAssert.AreEqual(new[] { storedResourceNode }, stored.NodeGraph.Groups.Single(group => group.Id == groupA.Id).Nodes.ToArray());
			CollectionAssert.AreEqual(new[] { storedResourceNode, storedPoolNode }, stored.NodeGraph.Groups.Single(group => group.Id == groupB.Id).Nodes.ToArray());
		}

		[TestMethod]
		public void NodeGraph_AddDuplicateNode_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};

			// Adding a node that is already part of the graph is blocked in-memory.
			var node = new JobResourcePoolNode(pool);
			job.NodeGraph.Add(node);

			Assert.ThrowsException<ArgumentException>(() => job.NodeGraph.Add(node));
			Assert.AreEqual(1, job.NodeGraph.Nodes.Count);
		}

		[TestMethod]
		public void NodeGraph_AddExistingNodeFromAnotherJob_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var sourceJob = new Job
			{
				Name = $"{prefix}_SourceJob",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};

			sourceJob.NodeGraph.Add(new JobResourcePoolNode(pool));
			sourceJob = objectCreator.CreateJob(sourceJob);

			var storedNode = TestContext.Api.Jobs.Read(sourceJob.Id).NodeGraph.Nodes.Single();

			var targetJob = new Job
			{
				Name = $"{prefix}_TargetJob",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};

			// An existing node belongs to the job it was read from, so it cannot be taken over by another job.
			Assert.ThrowsException<ArgumentException>(() => targetJob.NodeGraph.Add(storedNode));
			Assert.AreEqual(0, targetJob.NodeGraph.Nodes.Count);
		}

		[TestMethod]
		public void NodeGraph_CreateJob_DuplicateResources_NodeIsActuallyAdded()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};

			var nodeA = new JobResourceNode(pool, resource);
			var nodeB = new JobResourceNode(pool, resource);
			job.NodeGraph.Add(nodeA).Add(nodeB);

			objectCreator.CreateJob(job);

			Assert.AreEqual(2, job.NodeGraph.Nodes.Count);
			Assert.AreEqual(2, job.NodeGraph.Nodes.OfType<JobResourceNode>().Count());
		}

		[TestMethod]
		public void NodeGraph_CreateJob_NonExistingResource_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var missingResourceId = Guid.NewGuid();
			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};
			var node = new JobResourceNode(pool.Id, missingResourceId);
			job.NodeGraph.Add(node);

			try
			{
				objectCreator.CreateJob(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobNodeGraphInvalidResourceNodeError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(node.Id, error.NodeId);
				Assert.AreEqual(missingResourceId, error.ResourceId);
				Assert.AreEqual(pool.Id, error.ResourcePoolId);
				Assert.AreEqual($"Resource with ID '{missingResourceId}' does not exist.", error.ErrorMessage);
			}
		}

		[TestMethod]
		public void NodeGraph_CreateJob_ResourceNotComplete_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			// Leave resource in Draft state (do not Complete).
			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};
			var node = new JobResourceNode(pool, resource);
			job.NodeGraph.Add(node);

			try
			{
				objectCreator.CreateJob(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobNodeGraphInvalidResourceNodeError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(node.Id, error.NodeId);
				Assert.AreEqual(resource.Id, error.ResourceId);
				Assert.AreEqual($"Resource with ID '{resource.Id}' is not in a valid state. Only resources in 'Complete' state can be used.", error.ErrorMessage);
			}
		}

		[TestMethod]
		public void NodeGraph_CreateJob_ResourcePoolNotComplete_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			// Pool stays in Draft.
			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};
			var node = new JobResourcePoolNode(pool);
			job.NodeGraph.Add(node);

			try
			{
				objectCreator.CreateJob(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobNodeGraphInvalidResourcePoolNodeError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(node.Id, error.NodeId);
				Assert.AreEqual(pool.Id, error.ResourcePoolId);
				Assert.AreEqual($"Resource pool with ID '{pool.Id}' is not in a valid state. Only resource pools in 'Complete' state can be used.", error.ErrorMessage);
			}
		}

		[TestMethod]
		public void NodeGraph_CreateJob_NonExistingResourcePool_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var missingPoolId = Guid.NewGuid();
			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};
			var node = new JobResourcePoolNode(missingPoolId);
			job.NodeGraph.Add(node);

			try
			{
				objectCreator.CreateJob(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobNodeGraphInvalidResourcePoolNodeError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(node.Id, error.NodeId);
				Assert.AreEqual(missingPoolId, error.ResourcePoolId);
				Assert.AreEqual($"Resource pool with ID '{missingPoolId}' does not exist.", error.ErrorMessage);
			}
		}

		[TestMethod]
		public void NodeGraph_CreateJob_ResourceNotInSpecifiedPool_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var poolA = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_PoolA" });
			poolA = TestContext.Api.ResourcePools.Complete(poolA);
			var poolB = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_PoolB" });
			poolB = TestContext.Api.ResourcePools.Complete(poolB);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(poolA);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};
			var node = new JobResourceNode(poolB, resource);
			job.NodeGraph.Add(node);

			try
			{
				objectCreator.CreateJob(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobNodeGraphInvalidResourceNodeError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(node.Id, error.NodeId);
				Assert.AreEqual(resource.Id, error.ResourceId);
				Assert.AreEqual(poolB.Id, error.ResourcePoolId);
				Assert.AreEqual($"Resource with ID '{resource.Id}' is not part of resource pool with ID '{poolB.Id}'.", error.ErrorMessage);
			}
		}

		[TestMethod]
		public void NodeGraph_CreateJob_NodeAliasTooLong_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};
			var node = new JobResourcePoolNode(pool)
			{
				Alias = new string('a', 151),
			};
			job.NodeGraph.Add(node);

			try
			{
				objectCreator.CreateJob(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobNodeGraphInvalidNodeAliasError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(node.Id, error.NodeId);
				Assert.AreEqual(node.Alias, error.Alias);
				Assert.AreEqual("Alias exceeds maximum length of 150 characters.", error.ErrorMessage);
			}
		}

		[TestMethod]
		public void NodeGraph_CreateJob_ConnectionLinksNodeToItself_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};
			var node = new JobResourcePoolNode(pool);
			job.NodeGraph.Add(node).Connect(node, node);

			try
			{
				objectCreator.CreateJob(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobNodeGraphInvalidConnectionNodeError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(node.Id, error.NodeId);
				Assert.AreEqual(job.NodeGraph.Connections.Single().Id, error.ConnectionId);
				Assert.AreEqual("Connection cannot link a node to itself.", error.ErrorMessage);
			}
		}

		[TestMethod]
		public void NodeGraph_CreateJob_MultipleNodeErrors_AllReported()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var missingResourceId = Guid.NewGuid();
			var missingPoolId = Guid.NewGuid();

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};
			var badResourceNode = new JobResourceNode(pool.Id, missingResourceId);
			var badPoolNode = new JobResourcePoolNode(missingPoolId);
			var aliasNode = new JobResourcePoolNode(pool)
			{
				Alias = new string('b', 151),
			};
			job.NodeGraph.Add(badResourceNode).Add(badPoolNode).Add(aliasNode);

			try
			{
				objectCreator.CreateJob(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var nodeGraphErrors = ex.TraceData.ErrorData.OfType<JobNodeGraphError>().ToList();
				Assert.AreEqual(3, nodeGraphErrors.Count);
				Assert.IsTrue(nodeGraphErrors.All(x => x.Id == job.Id));

				Assert.AreEqual(1, nodeGraphErrors.OfType<JobNodeGraphInvalidResourceNodeError>().Count());
				Assert.AreEqual(1, nodeGraphErrors.OfType<JobNodeGraphInvalidResourcePoolNodeError>().Count());
				Assert.AreEqual(1, nodeGraphErrors.OfType<JobNodeGraphInvalidNodeAliasError>().Count());
			}
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_AddInvalidResourceNode_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			});

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var missingResourceId = Guid.NewGuid();
			var node = new JobResourceNode(pool.Id, missingResourceId);
			job.NodeGraph.Add(node);

			try
			{
				TestContext.Api.Jobs.Update(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobNodeGraphInvalidResourceNodeError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(node.Id, error.NodeId);
				Assert.AreEqual(missingResourceId, error.ResourceId);
			}
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_AddInvalidResourcePoolNode_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			});

			var missingResourcePoolId = Guid.NewGuid();
			var node = new JobResourcePoolNode(missingResourcePoolId);
			job.NodeGraph.Add(node);

			try
			{
				TestContext.Api.Jobs.Update(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobNodeGraphInvalidResourcePoolNodeError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(node.Id, error.NodeId);
				Assert.AreEqual(missingResourcePoolId, error.ResourcePoolId);
			}
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_AddValidAndInvalidNodes_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			});


			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var missingResourcePoolId = Guid.NewGuid();
			var validResourceNode = new JobResourceNode(pool, resource);
			var invalidResourceNode = new JobResourceNode(missingResourcePoolId, resource);
			var invalidResourcePoolNode = new JobResourcePoolNode(missingResourcePoolId);
			job.NodeGraph.Add(validResourceNode);
			job.NodeGraph.Add(invalidResourceNode);
			job.NodeGraph.Add(invalidResourcePoolNode);

			try
			{
				TestContext.Api.Jobs.Update(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var resourcePoolError = ex.TraceData.ErrorData.OfType<JobNodeGraphInvalidResourcePoolNodeError>().SingleOrDefault();
				Assert.IsNotNull(resourcePoolError);
				Assert.AreEqual(job.Id, resourcePoolError.Id);
				Assert.AreEqual(missingResourcePoolId, resourcePoolError.ResourcePoolId);

				var resourceError = ex.TraceData.ErrorData.OfType<JobNodeGraphInvalidResourceNodeError>().SingleOrDefault();
				Assert.IsNotNull(resourceError);
				Assert.AreEqual(job.Id, resourceError.Id);
				Assert.AreEqual(resource.Id, resourceError.ResourceId);
				Assert.AreEqual(missingResourcePoolId, resourceError.ResourcePoolId);
			}
		}

		[TestMethod]
		public void NodeGraph_CreateJobs_BulkOneInvalid_OnlyInvalidIsReported()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var validJob = new Job
			{
				Name = $"{prefix}_Valid",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};
			validJob.NodeGraph.Add(new JobResourceNode(pool, resource));

			var invalidJob = new Job
			{
				Name = $"{prefix}_Invalid",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};
			var missingResourceId = Guid.NewGuid();
			var invalidNode = new JobResourceNode(pool.Id, missingResourceId);
			invalidJob.NodeGraph.Add(invalidNode);

			try
			{
				objectCreator.CreateJobs([validJob, invalidJob]);
				Assert.Fail("Expected MediaOpsBulkException was not thrown.");
			}
			catch (MediaOpsBulkException<Guid> bulkException)
			{
				Assert.IsTrue(bulkException.Result.SuccessfulIds.Contains(validJob.Id));
				Assert.IsTrue(bulkException.Result.UnsuccessfulIds.Contains(invalidJob.Id));

				Assert.IsTrue(bulkException.Result.TraceDataPerItem.TryGetValue(invalidJob.Id, out var invalidTrace));
				var error = invalidTrace.ErrorData.OfType<JobNodeGraphInvalidResourceNodeError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(invalidJob.Id, error.Id);
				Assert.AreEqual(invalidNode.Id, error.NodeId);
				Assert.AreEqual(missingResourceId, error.ResourceId);
			}
		}

		[TestMethod]
		public void NodeGraph_CreateJob_HappyPath_EmptyNodeGraph()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};
			job = objectCreator.CreateJob(job);

			Assert.IsNotNull(job);
			Assert.AreEqual(0, job.NodeGraph.Nodes.Count);
			Assert.AreEqual(0, job.NodeGraph.Connections.Count);
		}

		[TestMethod]
		public void NodeGraph_CreateJob_NodeAliasAtMaxLength_Succeeds()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};
			var node = new JobResourcePoolNode(pool)
			{
				Alias = new string('a', 150),
			};
			job.NodeGraph.Add(node);

			job = objectCreator.CreateJob(job);

			Assert.IsNotNull(job);
			Assert.AreEqual(1, job.NodeGraph.Nodes.Count);
			Assert.AreEqual(new string('a', 150), job.NodeGraph.Nodes.Single().Alias);
		}

		[TestMethod]
		public void NodeGraph_CreateJob_ResourceNodeWithDraftPool_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			// Pool stays in Draft.
			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });

			var completePool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_CompletePool" });
			completePool = TestContext.Api.ResourcePools.Complete(completePool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(completePool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
			};
			var node = new JobResourceNode(pool.Id, resource.Id);
			job.NodeGraph.Add(node);

			try
			{
				objectCreator.CreateJob(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobNodeGraphInvalidResourceNodeError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(node.Id, error.NodeId);
				Assert.AreEqual(resource.Id, error.ResourceId);
				Assert.AreEqual(pool.Id, error.ResourcePoolId);
				Assert.AreEqual($"Resource pool with ID '{pool.Id}' is not in a valid state. Only resource pools in 'Complete' state can be used.", error.ErrorMessage);
			}
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_Draft_AddValidResourceNode_NodeIsActuallyAdded()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var job = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			});

			Assert.AreEqual(0, job.NodeGraph.Nodes.Count);

			var node = new JobResourceNode(pool, resource);
			job.NodeGraph.Add(node);

			job = TestContext.Api.Jobs.Update(job);

			Assert.AreEqual(1, job.NodeGraph.Nodes.Count);
			Assert.IsNotNull(job.NodeGraph.Nodes.OfType<JobResourceNode>().SingleOrDefault());
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_Tentative_AddValidResourceNode_NodeIsActuallyAdded()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var job = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			});

			job = TestContext.Api.Jobs.SaveAsTentative(job);
			Assert.AreEqual(0, job.NodeGraph.Nodes.Count);

			var node = new JobResourceNode(pool, resource);
			job.NodeGraph.Add(node);

			job = TestContext.Api.Jobs.Update(job);

			Assert.AreEqual(1, job.NodeGraph.Nodes.Count);
			Assert.IsNotNull(job.NodeGraph.Nodes.OfType<JobResourceNode>().SingleOrDefault());
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_Tentative_SwapValidResourceNode_NodeIsActuallySwapped()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var replacementResource = new UnmanagedResource { Name = $"{prefix}_ReplacementResource" }.AssignToPool(pool);
			replacementResource = objectCreator.CreateResource(replacementResource);
			replacementResource = TestContext.Api.Resources.Complete(replacementResource);

			var node = new JobResourceNode(pool, resource);
			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};

			job.NodeGraph.Add(node);

			job = objectCreator.CreateJob(job);
			job = TestContext.Api.Jobs.SaveAsTentative(job);

			var replacementNode = new JobResourceNode(pool, replacementResource);
			job.NodeGraph.Swap(job.NodeGraph.Nodes.Single(), replacementNode);

			job = TestContext.Api.Jobs.Update(job);

			var read = TestContext.Api.Jobs.Read(job.Id);
			Assert.IsNotNull(read);
			Assert.AreEqual(1, read.NodeGraph.Nodes.Count);
			Assert.IsFalse(read.NodeGraph.Nodes.Any(n => n.Id == node.Id));
			Assert.IsTrue(read.NodeGraph.Nodes.Any(n => n.Id == replacementNode.Id));

			var readNode = read.NodeGraph.Nodes.OfType<JobResourceNode>().Single();
			Assert.AreEqual(replacementResource.Id, readNode.ResourceId);
			Assert.AreEqual(pool.Id, readNode.ResourcePoolId);
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_Draft_SwapResourceNodeToPoolNode_NodeIsReturnedToPool()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var node = new JobResourceNode(pool, resource);
			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};

			job.NodeGraph.Add(node);

			job = objectCreator.CreateJob(job);
			Assert.AreEqual(JobState.Draft, job.State);

			var poolNode = new JobResourcePoolNode(pool);
			job.NodeGraph.Swap(job.NodeGraph.Nodes.Single(), poolNode);

			job = TestContext.Api.Jobs.Update(job);

			var read = TestContext.Api.Jobs.Read(job.Id);
			Assert.IsNotNull(read);
			Assert.AreEqual(1, read.NodeGraph.Nodes.Count);

			var readNode = read.NodeGraph.Nodes.OfType<JobResourcePoolNode>().Single();
			Assert.AreEqual(poolNode.Id, readNode.Id);
			Assert.AreEqual(pool.Id, readNode.ResourcePoolId);
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_Tentative_SwapResourceNodeToPoolNode_NodeIsReturnedToPool()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var node = new JobResourceNode(pool, resource);
			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};

			job.NodeGraph.Add(node);

			job = objectCreator.CreateJob(job);
			job = TestContext.Api.Jobs.SaveAsTentative(job);

			Assert.AreEqual(1, GetReservationResourceUsages(job.Id).Count, "Expected the resource node to be booked on the core reservation.");

			var poolNode = new JobResourcePoolNode(pool);
			job.NodeGraph.Swap(job.NodeGraph.Nodes.Single(), poolNode);

			job = TestContext.Api.Jobs.Update(job);

			Assert.AreEqual(0, GetReservationResourceUsages(job.Id).Count, "Expected the resource to be released from the core reservation.");

			var read = TestContext.Api.Jobs.Read(job.Id);
			Assert.IsNotNull(read);
			Assert.AreEqual(1, read.NodeGraph.Nodes.Count);
			Assert.IsFalse(read.NodeGraph.Nodes.Any(n => n.Id == node.Id));

			var readNode = read.NodeGraph.Nodes.OfType<JobResourcePoolNode>().Single();
			Assert.AreEqual(poolNode.Id, readNode.Id);
			Assert.AreEqual(pool.Id, readNode.ResourcePoolId);
		}

		[TestMethod]
		public void NodeGraph_ConfirmJob_Tentative_WithNodeReturnedToPool_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var node = new JobResourceNode(pool, resource);
			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime.AddMinutes(1),
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime.AddMinutes(1),
				PostRollEnd = currentTime.AddMinutes(10),
			};

			job.NodeGraph.Add(node);

			job = objectCreator.CreateJob(job);
			job = TestContext.Api.Jobs.SaveAsTentative(job);

			job.NodeGraph.Swap(job.NodeGraph.Nodes.Single(), new JobResourcePoolNode(pool));
			job = TestContext.Api.Jobs.Update(job);

			try
			{
				TestContext.Api.Jobs.Confirm(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobResourceNotAssignedError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
			}
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_Confirmed_SwapResourceNodeToPoolNode_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var node = new JobResourceNode(pool, resource);
			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime.AddMinutes(1),
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime.AddMinutes(1),
				PostRollEnd = currentTime.AddMinutes(10),
			};

			job.NodeGraph.Add(node);

			job = objectCreator.CreateJob(job);
			job = TestContext.Api.Jobs.SaveAsTentative(job);
			job = TestContext.Api.Jobs.Confirm(job);

			job.NodeGraph.Swap(job.NodeGraph.Nodes.Single(), new JobResourcePoolNode(pool));

			try
			{
				TestContext.Api.Jobs.Update(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobResourcePoolNodeNotAllowedError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
			}

			var read = TestContext.Api.Jobs.Read(job.Id);
			Assert.IsNotNull(read);
			Assert.AreEqual(1, read.NodeGraph.Nodes.Count);
			Assert.AreEqual(resource.Id, read.NodeGraph.Nodes.OfType<JobResourceNode>().Single().ResourceId);
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_Confirmed_AddValidResourceNode_NodeIsActuallyAdded()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var job = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime.AddMinutes(1),
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime.AddMinutes(1),
				PostRollEnd = currentTime.AddMinutes(10),
			});

			job = TestContext.Api.Jobs.SaveAsTentative(job);
			job = TestContext.Api.Jobs.Confirm(job);
			Assert.AreEqual(0, job.NodeGraph.Nodes.Count);

			var node = new JobResourceNode(pool, resource);
			job.NodeGraph.Add(node);

			job = TestContext.Api.Jobs.Update(job);

			Assert.AreEqual(1, job.NodeGraph.Nodes.Count);
			Assert.IsNotNull(job.NodeGraph.Nodes.OfType<JobResourceNode>().SingleOrDefault());
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_Completed_AddValidResourceNode_Fails()
		{
			var prefix = Guid.NewGuid();
			var pastTime = DateTime.UtcNow.AddMinutes(-30).RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var job = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_Job",
				Start = pastTime,
				End = pastTime.AddMinutes(10),
				PreRollStart = pastTime,
				PostRollEnd = pastTime.AddMinutes(10),
			});

			job = TestContext.Api.Jobs.MarkAsCompleted(job);
			Assert.AreEqual(0, job.NodeGraph.Nodes.Count);

			var node = new JobResourceNode(pool, resource);
			job.NodeGraph.Add(node);

			try
			{
				job = TestContext.Api.Jobs.Update(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobInvalidStateError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
			}
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_Draft_AddValidResourcePoolNode_NodeIsActuallyAdded()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var job = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			});

			Assert.AreEqual(0, job.NodeGraph.Nodes.Count);

			var node = new JobResourcePoolNode(pool);
			job.NodeGraph.Add(node);

			job = TestContext.Api.Jobs.Update(job);

			Assert.AreEqual(1, job.NodeGraph.Nodes.Count);
			Assert.IsNotNull(job.NodeGraph.Nodes.OfType<JobResourcePoolNode>().SingleOrDefault());
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_Tentative_AddValidResourcePoolNode_NodeIsActuallyAdded()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var job = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			});

			job = TestContext.Api.Jobs.SaveAsTentative(job);
			Assert.AreEqual(0, job.NodeGraph.Nodes.Count);

			var node = new JobResourcePoolNode(pool);
			job.NodeGraph.Add(node);

			job = TestContext.Api.Jobs.Update(job);

			Assert.AreEqual(1, job.NodeGraph.Nodes.Count);
			Assert.IsNotNull(job.NodeGraph.Nodes.OfType<JobResourcePoolNode>().SingleOrDefault());
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_Confirmed_AddValidResourcePoolNode_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var job = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			});

			job = TestContext.Api.Jobs.SaveAsTentative(job);
			job = TestContext.Api.Jobs.Confirm(job);
			Assert.AreEqual(0, job.NodeGraph.Nodes.Count);

			var node = new JobResourcePoolNode(pool);
			job.NodeGraph.Add(node);

			try
			{
				job = TestContext.Api.Jobs.Update(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobResourcePoolNodeNotAllowedError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
			}
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_Completed_AddValidResourcePoolNode_Fails()
		{
			var prefix = Guid.NewGuid();
			var pastTime = DateTime.UtcNow.AddMinutes(-30).RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var job = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_Job",
				Start = pastTime,
				End = pastTime.AddMinutes(10),
				PreRollStart = pastTime,
				PostRollEnd = pastTime.AddMinutes(10),
			});

			job = TestContext.Api.Jobs.MarkAsCompleted(job);
			Assert.AreEqual(0, job.NodeGraph.Nodes.Count);

			var node = new JobResourcePoolNode(pool);
			job.NodeGraph.Add(node);

			try
			{
				job = TestContext.Api.Jobs.Update(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobInvalidStateError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
			}
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_Draft_ResourceInUse_NodeIsActuallyAdded()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_PoolA" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var jobA = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_JobA",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			});
			jobA = TestContext.Api.Jobs.SaveAsTentative(jobA);

			var jobB = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_JobB",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			});

			var nodeA = new JobResourceNode(pool, resource);
			var nodeB = new JobResourceNode(pool, resource);
			jobA.NodeGraph.Add(nodeA);
			jobA = TestContext.Api.Jobs.Update(jobA);
			Assert.AreEqual(1, jobA.NodeGraph.Nodes.Count);

			jobB.NodeGraph.Add(nodeB);

			jobB = TestContext.Api.Jobs.Update(jobB);

			Assert.AreEqual(1, jobB.NodeGraph.Nodes.Count);
			Assert.IsNotNull(jobB.NodeGraph.Nodes.OfType<JobResourceNode>().SingleOrDefault());
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_Tentative_DuplicateResources_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();
			
			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);
			
			var capacity = new NumberCapacity
			{
				Name = $"{prefix}_Capacity",
			};
			objectCreator.CreateCapacities([capacity]);

			var capacitySettings = new NumberCapacitySetting(capacity)
			{
				Value = 1,
			};

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource.AddCapacity(capacitySettings);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var job = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			});

			job = TestContext.Api.Jobs.SaveAsTentative(job);
			Assert.AreEqual(0, job.NodeGraph.Nodes.Count);

			var nodeA = new JobResourceNode(pool, resource);
			var nodeB = new JobResourceNode(pool, resource);
			job.NodeGraph.Add(nodeA).Add(nodeB);
			nodeA.OrchestrationSettings.AddCapacity(capacitySettings);
			nodeB.OrchestrationSettings.AddCapacity(capacitySettings);

			try
			{
				job = TestContext.Api.Jobs.Update(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<MediaOpsErrorData>().SingleOrDefault();
				Assert.IsNotNull(error);

				var jobResourceNotAvailableError = error as JobResourceNotAvailableError;
				Assert.IsNotNull(jobResourceNotAvailableError);
				Assert.AreEqual(job.Id, jobResourceNotAvailableError.Id, "Expected the error to report the job that cannot be updated.");
				Assert.AreEqual(resource.Id, jobResourceNotAvailableError.ResourceId, "Expected the error to report the unavailable resource of that job.");
			}
		}

		// Use case 1: Job A, B and C have the same time.
		[DataRow(5, 15, DisplayName = "Job A, B and C have the same time")]

		// Use case 2: Job B and C have the same time, but job A overlaps in the near future.
		[DataRow(10, 20, DisplayName = "Job A overlaps job B and C in the near future")]

		// Use case 3: Job B and C have the same time, but job A overlaps and starts earlier.
		[DataRow(0, 10, DisplayName = "Job A overlaps job B and C but starts earlier")]
		[TestMethod]
		public void NodeGraph_UpdateJob_Tentative_ResourceInUse_Fails(int jobAStartOffsetInMinutes, int jobAEndOffsetInMinutes)
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var jobAStart = currentTime.AddMinutes(jobAStartOffsetInMinutes);
			var jobAEnd = currentTime.AddMinutes(jobAEndOffsetInMinutes);

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_PoolA" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resourceA = new UnmanagedResource { Name = $"{prefix}_ResourceA" }.AssignToPool(pool);
			resourceA = objectCreator.CreateResource(resourceA);
			resourceA = TestContext.Api.Resources.Complete(resourceA);

			var resourceB = new UnmanagedResource { Name = $"{prefix}_ResourceB" }.AssignToPool(pool);
			resourceB = objectCreator.CreateResource(resourceB);
			resourceB = TestContext.Api.Resources.Complete(resourceB);

			var jobA = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_JobA",
				Start = jobAStart,
				End = jobAEnd,
				PreRollStart = jobAStart,
				PostRollEnd = jobAEnd,
			});
			jobA = TestContext.Api.Jobs.SaveAsTentative(jobA);

			var jobB = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_JobB",
				Start = currentTime.AddMinutes(5),
				End = currentTime.AddMinutes(15),
				PreRollStart = currentTime.AddMinutes(5),
				PostRollEnd = currentTime.AddMinutes(15),
			});
			jobB = TestContext.Api.Jobs.SaveAsTentative(jobB);

			var jobC = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_JobC",
				Start = currentTime.AddMinutes(5),
				End = currentTime.AddMinutes(15),
				PreRollStart = currentTime.AddMinutes(5),
				PostRollEnd = currentTime.AddMinutes(15),
			});
			jobC = TestContext.Api.Jobs.SaveAsTentative(jobC);

			jobA.NodeGraph
				.Add(new JobResourceNode(pool, resourceA))
				.Add(new JobResourceNode(pool, resourceB));
			jobA = TestContext.Api.Jobs.Update(jobA);
			Assert.AreEqual(2, jobA.NodeGraph.Nodes.Count);

			jobB.NodeGraph.Add(new JobResourceNode(pool, resourceA));
			jobC.NodeGraph.Add(new JobResourceNode(pool, resourceB));

			try
			{
				TestContext.Api.Jobs.Update([jobB, jobC]);
				Assert.Fail("Expected MediaOpsBulkException was not thrown.");
			}
			catch (MediaOpsBulkException<Guid> ex)
			{
				CollectionAssert.AreEquivalent(new[] { jobB.Id, jobC.Id }, ex.Result.UnsuccessfulIds.ToArray(), "Expected both jobs to fail.");

				AssertResourceNotAvailable(ex, jobB.Id, resourceA.Id, jobA.Id);
				AssertResourceNotAvailable(ex, jobC.Id, resourceB.Id, jobA.Id);
			}
		}

		// Extending a job into a later job that uses the same resource is how operators typically run into a conflict.
		[TestMethod]
		public void NodeGraph_UpdateJob_ExtendIntoJobUsingSameResource_ReportsConflictingJob()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var jobToExtend = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_JobToExtend",
				Start = currentTime.AddMinutes(5),
				End = currentTime.AddMinutes(15),
				PreRollStart = currentTime.AddMinutes(5),
				PostRollEnd = currentTime.AddMinutes(15),
			});
			jobToExtend = TestContext.Api.Jobs.SaveAsTentative(jobToExtend);
			jobToExtend.NodeGraph.Add(new JobResourceNode(pool, resource));
			jobToExtend = TestContext.Api.Jobs.Update(jobToExtend);

			var laterJob = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_LaterJob",
				Start = currentTime.AddMinutes(20),
				End = currentTime.AddMinutes(30),
				PreRollStart = currentTime.AddMinutes(20),
				PostRollEnd = currentTime.AddMinutes(30),
			});
			laterJob = TestContext.Api.Jobs.SaveAsTentative(laterJob);
			laterJob.NodeGraph.Add(new JobResourceNode(pool, resource));
			laterJob = TestContext.Api.Jobs.Update(laterJob);

			jobToExtend.End = currentTime.AddMinutes(25);
			jobToExtend.PostRollEnd = currentTime.AddMinutes(25);

			var ex = Assert.ThrowsException<MediaOpsException>(() => TestContext.Api.Jobs.Update(jobToExtend));

			var error = ex.TraceData.ErrorData.OfType<JobResourceNotAvailableError>().Single();
			Assert.AreEqual(jobToExtend.Id, error.Id, "Expected the error to report the job that cannot be extended.");
			Assert.AreEqual(resource.Id, error.ResourceId, "Expected the error to report the unavailable resource.");
			CollectionAssert.AreEqual(new[] { laterJob.Id }, error.ConflictingJobIds.ToArray(), "Expected the error to report the job that uses the resource.");
			Assert.AreEqual(
				$"Resource '{resource.Name}' is not available during the requested time range. It is already in use by 1 other booking(s).",
				ex.Message,
				"Expected the exception message to describe the conflict.");
		}

		private static void AssertResourceNotAvailable(MediaOpsBulkException<Guid> ex, Guid jobId, Guid resourceId, Guid conflictingJobId)
		{
			Assert.IsTrue(ex.Result.TraceDataPerItem.TryGetValue(jobId, out var traceData), $"Expected trace data for job {jobId}.");

			var error = traceData.ErrorData.OfType<JobResourceNotAvailableError>().Single();
			Assert.AreEqual(jobId, error.Id, "Expected the error to report the job that cannot be updated.");
			Assert.AreEqual(resourceId, error.ResourceId, "Expected the error to report the unavailable resource of that job.");
			CollectionAssert.AreEqual(new[] { conflictingJobId }, error.ConflictingJobIds.ToArray(), "Expected the error to report the job that already uses the resource.");
		}

		[TestMethod]
		public void NodeGraph_ConfirmJob_AddResourceWithMandatoryConfiguration_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_PoolA" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var job = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_JobA",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			});

			job = TestContext.Api.Jobs.SaveAsTentative(job);

			var configuration = objectCreator.CreateConfiguration(new TextConfiguration
			{
				Name = $"{prefix}_MandatoryConfiguration",
				IsMandatory = true,
			});

			var node = new JobResourceNode(pool, resource);
			node.OrchestrationSettings.AddConfiguration(new TextConfigurationSetting(configuration));

			job.NodeGraph.Add(node);

			// TODO: Check if this should be allowed on confirmed jobs after adding node with mandatory configuration.
			job = TestContext.Api.Jobs.Update(job);

			try
			{
				job = TestContext.Api.Jobs.Confirm(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobNodeMissingMandatoryConfigurationError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(node.Id, error.NodeId);
			}
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_AddConnection_ConnectionIsActuallyAdded()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var resourceNode = new JobResourceNode(pool, resource);
			var poolNode = new JobResourcePoolNode(pool);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};
			job.NodeGraph.Add(resourceNode).Add(poolNode);
			job = objectCreator.CreateJob(job);

			Assert.AreEqual(0, job.NodeGraph.Connections.Count);

			var fromNode = job.NodeGraph.Nodes.OfType<JobResourceNode>().Single();
			var toNode = job.NodeGraph.Nodes.OfType<JobResourcePoolNode>().Single();
			job.NodeGraph.Connect(fromNode, toNode);

			job = TestContext.Api.Jobs.Update(job);

			Assert.AreEqual(1, job.NodeGraph.Connections.Count);
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_RemoveConnection_ConnectionIsActuallyRemoved()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var resourceNode = new JobResourceNode(pool, resource);
			var poolNode = new JobResourcePoolNode(pool);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};
			job.NodeGraph.Add(resourceNode).Add(poolNode).Connect(resourceNode, poolNode);
			job = objectCreator.CreateJob(job);

			Assert.AreEqual(1, job.NodeGraph.Connections.Count);

			job.NodeGraph.Disconnect(job.NodeGraph.Connections.Single());

			job = TestContext.Api.Jobs.Update(job);

			Assert.AreEqual(0, job.NodeGraph.Connections.Count);
			Assert.AreEqual(2, job.NodeGraph.Nodes.Count);
		}

		[TestMethod]
		public void NodeGraph_UpdateJob_RemoveNode_NodeIsActuallyRemoved()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var resourceNode = new JobResourceNode(pool, resource);
			var poolNode = new JobResourcePoolNode(pool);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};
			job.NodeGraph.Add(resourceNode).Add(poolNode);

			job = objectCreator.CreateJob(job);

			Assert.AreEqual(2, job.NodeGraph.Nodes.Count);

			job.NodeGraph.Remove(job.NodeGraph.Nodes.OfType<JobResourceNode>().Single());

			job = TestContext.Api.Jobs.Update(job);

			Assert.AreEqual(1, job.NodeGraph.Nodes.Count);
			Assert.IsNull(job.NodeGraph.Nodes.OfType<JobResourceNode>().SingleOrDefault());
			Assert.IsNotNull(job.NodeGraph.Nodes.OfType<JobResourcePoolNode>().SingleOrDefault());
		}

		[TestMethod]
		public void NodeGraph_CreateJob_WithParentChildLink_HappyPath()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};

			var parentNode = new JobResourcePoolNode(pool);
			var childNode = new JobResourceNode(pool, resource);

			job.NodeGraph
				.Add(parentNode)
				.Add(childNode)
				.Link(parentNode, childNode);

			job = objectCreator.CreateJob(job);

			Assert.IsNotNull(job);
			Assert.AreEqual(2, job.NodeGraph.Nodes.Count);

			var persistedParent = job.NodeGraph.GetParent(job.NodeGraph.Nodes.Single(x => x.Id == childNode.Id));
			Assert.IsNotNull(persistedParent);
			Assert.AreEqual(parentNode.Id, persistedParent.Id);

			var persistedChildren = job.NodeGraph.GetChildren(job.NodeGraph.Nodes.Single(x => x.Id == parentNode.Id)).ToList();
			Assert.AreEqual(1, persistedChildren.Count);
			Assert.AreEqual(childNode.Id, persistedChildren.Single().Id);
		}

		[TestMethod]
		public void NodeGraph_RemoveParentNode_CascadesToChildren()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
			};

			var parentNode = new JobResourcePoolNode(pool);
			var childNode = new JobResourcePoolNode(pool);

			job.NodeGraph
				.Add(parentNode)
				.Add(childNode)
				.Link(parentNode, childNode);

			job.NodeGraph.Remove(parentNode);

			Assert.AreEqual(0, job.NodeGraph.Nodes.Count);
			Assert.IsNull(job.NodeGraph.GetParent(childNode));
		}

		[TestMethod]
		public void NodeGraph_Unlink_RemovesParentChildLink()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
			};

			var parentNode = new JobResourcePoolNode(pool);
			var childNode = new JobResourcePoolNode(pool);

			job.NodeGraph
				.Add(parentNode)
				.Add(childNode)
				.Link(parentNode, childNode);

			Assert.AreEqual(parentNode.Id, job.NodeGraph.GetParent(childNode).Id);

			job.NodeGraph.Unlink(childNode);

			Assert.IsNull(job.NodeGraph.GetParent(childNode));
			Assert.IsFalse(job.NodeGraph.GetChildren(parentNode).Any());
			Assert.AreEqual(2, job.NodeGraph.Nodes.Count);
		}

		[TestMethod]
		public void NodeGraph_CreateJob_LinkNodeToItself_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
			};
			var node = new JobResourcePoolNode(pool);
			job.NodeGraph.Add(node).Link(node, node);

			try
			{
				objectCreator.CreateJob(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobNodeGraphInvalidLinkError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(node.Id, error.ParentNodeId);
				Assert.AreEqual(node.Id, error.ChildNodeId);
				Assert.AreEqual("A node cannot be linked to itself.", error.ErrorMessage);
			}
		}

		[TestMethod]
		public void NodeGraph_CreateJob_CascadedLink_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
			};
			var nodeA = new JobResourcePoolNode(pool);
			var nodeB = new JobResourcePoolNode(pool);
			var nodeC = new JobResourcePoolNode(pool);

			job.NodeGraph
				.Add(nodeA)
				.Add(nodeB)
				.Add(nodeC)
				.Link(nodeA, nodeB)
				.Link(nodeB, nodeC);

			try
			{
				objectCreator.CreateJob(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobNodeGraphInvalidLinkError>().FirstOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
			}
		}

		[TestMethod]
		public void NodeGraph_CreateJob_ChildNodeWithConnection_Fails()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
			};
			var parentNode = new JobResourcePoolNode(pool);
			var childNode = new JobResourcePoolNode(pool);
			var otherNode = new JobResourcePoolNode(pool);

			job.NodeGraph
				.Add(parentNode)
				.Add(childNode)
				.Add(otherNode)
				.Link(parentNode, childNode)
				.Connect(childNode, otherNode);

			try
			{
				objectCreator.CreateJob(job);
				Assert.Fail("Expected MediaOpsException was not thrown.");
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobNodeGraphInvalidLinkError>().SingleOrDefault();
				Assert.IsNotNull(error);
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(parentNode.Id, error.ParentNodeId);
				Assert.AreEqual(childNode.Id, error.ChildNodeId);
				Assert.AreEqual($"Child node with ID '{childNode.Id}' cannot participate in any connection.", error.ErrorMessage);
			}
		}

		[TestMethod]
		public void NodeGraph_CreateDraftJob_NodeTimingsSpanPreRollToPostRoll()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var preRollStart = currentTime.AddSeconds(-30);
			var start = currentTime;
			var end = currentTime.AddMinutes(10);
			var postRollEnd = end.AddSeconds(45);

			var pool = objectCreator.CreateResourcePool(new ResourcePool { Name = $"{prefix}_Pool" });
			pool = TestContext.Api.ResourcePools.Complete(pool);

			var resource = new UnmanagedResource { Name = $"{prefix}_Resource" }.AssignToPool(pool);
			resource = objectCreator.CreateResource(resource);
			resource = TestContext.Api.Resources.Complete(resource);

			var job = new Job
			{
				Name = $"{prefix}_Job",
				Start = start,
				End = end,
				PreRollStart = preRollStart,
				PostRollEnd = postRollEnd,
			};

			var resourceNode = new JobResourceNode(pool, resource);
			var poolNode = new JobResourcePoolNode(pool);

			job.NodeGraph
				.Add(resourceNode)
				.Add(poolNode)
				.Connect(resourceNode, poolNode);

			job = objectCreator.CreateJob(job);

			// Re-read the job so the assertions run against the persisted node timings rather than the in-memory graph.
			var read = TestContext.Api.Jobs.Read(job.Id);
			Assert.IsNotNull(read);
			Assert.AreEqual(2, read.NodeGraph.Nodes.Count);

			foreach (var node in read.NodeGraph.Nodes)
			{
				Assert.AreEqual(preRollStart, node.Start, $"Node '{node.Id}' should start at the pre-roll start.");
				Assert.AreEqual(postRollEnd, node.End, $"Node '{node.Id}' should end at the post-roll end.");
			}
		}

		private static List<ServiceResourceUsageDefinition> GetReservationResourceUsages(Guid jobId)
		{
			var reservations = TestContext.ResourceManagerHelper.GetReservationInstances(
				ReservationInstanceExposers.Properties.StringField("Job ID").Equal(Convert.ToString(jobId))).ToList();

			Assert.AreEqual(1, reservations.Count, "Expected exactly one core reservation for the job.");

			return reservations[0].ResourcesInReservationInstance.OfType<ServiceResourceUsageDefinition>().ToList();
		}
	}
}
