namespace RT_MediaOps.Plan.Workflow.Jobs
{
	using System;
	using System.Linq;

	using RT_MediaOps.Plan.Extensions;
	using RT_MediaOps.Plan.RegressionTests;

	using Skyline.DataMiner.Net.Messages.SLDataGateway;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.API;
	using Skyline.DataMiner.Solutions.MediaOps.Plan.Exceptions;

	using SLDataGateway.API.Querying;

	using JobError = Skyline.DataMiner.Solutions.MediaOps.Plan.API.JobError;

	[TestClass]
	[TestCategory("IntegrationTest")]
	public sealed class BasicTests : IDisposable
	{
		private readonly TestObjectCreator objectCreator;

		public BasicTests()
		{
			objectCreator = new TestObjectCreator(TestContext);
		}

		private static IntegrationTestContext TestContext => TestContextManager.SharedTestContext;

		public void Dispose()
		{
			objectCreator.Dispose();
		}

		[TestMethod]
		public void ReadAllJobs()
		{
			try
			{
				TestContext.Api.Jobs.Read().ToArray();
				return;
			}
			catch (Exception)
			{
				Assert.Fail();
			}
		}

		[TestMethod]
		public void ReadJobById()
		{
			var createdJob = CreateJob($"{Guid.NewGuid()}_Job");
			var firstJob = TestContext.Api.Jobs.Read(JobExposers.Id.Equal(createdJob.Id)).Single();

			var jobToVerify = TestContext.Api.Jobs.Read(firstJob.Id);

			Assert.AreEqual(firstJob, jobToVerify);
		}

		[TestMethod]
		public void ReadJobByName()
		{
			var createdJob = CreateJob($"{Guid.NewGuid()}_Job");
			var firstJob = TestContext.Api.Jobs.Read(JobExposers.Id.Equal(createdJob.Id)).Single();

			var jobToVerify = TestContext.Api.Jobs.Read(JobExposers.Name.Equal(firstJob.Name)).First();

			Assert.AreEqual(firstJob, jobToVerify);
		}

		private Job CreateJob(string name)
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();
			return objectCreator.CreateJob(new Job
			{
				Name = name,
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			});
		}

		[TestMethod]
		public void ReadWithEmptyFilterReturnsEmptyList()
		{
			var idsToRetrieve = new Guid[0];
			var emptyFilter = new ORFilterElement<Job>(idsToRetrieve.Select(x => JobExposers.Id.Equal(x)).ToArray());

			var jobs = TestContext.Api.Jobs.Read(emptyFilter);
			Assert.IsNotNull(jobs);
			Assert.AreEqual(0, jobs.Count());
		}

		[TestMethod]
		public void CountWithEmptyFilterReturnsZero()
		{
			var idsToRetrieve = new Guid[0];
			var emptyFilter = new ORFilterElement<Job>(idsToRetrieve.Select(x => JobExposers.Id.Equal(x)).ToArray());

			var count = TestContext.Api.Jobs.Count(emptyFilter);
			Assert.AreEqual(0, count);
		}

		[TestMethod]
		public void CountByIdReturnsSingleJob()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();
			var job = objectCreator.CreateJob(new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			});

			var count = TestContext.Api.Jobs.Count(JobExposers.Id.Equal(job.Id));
			Assert.AreEqual(1, count);
		}

		[TestMethod]
		public void CountByNameReturnsMatchingJob()
		{
			var name = $"{Guid.NewGuid()}_Job";
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			objectCreator.CreateJob(new Job
			{
				Name = name,
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			});

			var count = TestContext.Api.Jobs.Count(JobExposers.Name.Equal(name));
			Assert.AreEqual(1, count);
		}

		[TestMethod]
		public void CountByUnknownNameReturnsZero()
		{
			var count = TestContext.Api.Jobs.Count(JobExposers.Name.Equal($"{Guid.NewGuid()}_Unknown"));
			Assert.AreEqual(0, count);
		}

		[TestMethod]
		public void CountByUnknownIdReturnsZero()
		{
			var count = TestContext.Api.Jobs.Count(JobExposers.Id.Equal(Guid.NewGuid()));
			Assert.AreEqual(0, count);
		}

		[TestMethod]
		public void ReadWithEmptyQueryReturnsEmptyList()
		{
			var idsToRetrieve = new Guid[0];
			var emptyFilter = new ORFilterElement<Job>(idsToRetrieve.Select(x => JobExposers.Id.Equal(x)).ToArray());
			var queryWithEmptyFilter = emptyFilter.ToQuery();

			var jobs = TestContext.Api.Jobs.Read(queryWithEmptyFilter);
			Assert.IsNotNull(jobs);
			Assert.AreEqual(0, jobs.Count());
		}

		[TestMethod]
		public void HappyPathCrud()
		{
			var prefix = Guid.NewGuid();
			var name = $"{prefix}_Job";
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = new Job
			{
				Name = name,
				Description = "Initial description",
				Notes = "Initial notes",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};

			job = objectCreator.CreateJob(job);

			var read = TestContext.Api.Jobs.Read(job.Id);
			Assert.IsNotNull(read);
			Assert.AreEqual(name, read.Name);
			Assert.AreEqual("Initial description", read.Description);
			Assert.AreEqual("Initial notes", read.Notes);

			// Update
			var updatedName = name + "_updated";
			read.Name = updatedName;
			read.Description = "Updated description";
			var updated = TestContext.Api.Jobs.Update(read);
			Assert.AreEqual(updatedName, updated.Name);
			Assert.AreEqual("Updated description", updated.Description);

			var rereadAfterUpdate = TestContext.Api.Jobs.Read(job.Id);
			Assert.IsNotNull(rereadAfterUpdate);
			Assert.AreEqual(updatedName, rereadAfterUpdate.Name);
			Assert.AreEqual("Updated description", rereadAfterUpdate.Description);

			// Delete
			TestContext.Api.Jobs.Delete(rereadAfterUpdate);
			Assert.IsNull(TestContext.Api.Jobs.Read(job.Id));
		}

		[TestMethod]
		public void CreateOrUpdate_CreatesAndUpdatesInSameCall()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var newJob = new Job
			{
				Name = $"{prefix}_Job_New",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			};

			var existingJob = new Job
			{
				Name = $"{prefix}_Job_Existing",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			};
			existingJob = objectCreator.CreateJob(existingJob);

			existingJob.Description = "Updated via CreateOrUpdate";

			objectCreator.AssignJobKey(newJob);
			var results = TestContext.Api.Jobs.CreateOrUpdate(new[] { newJob, existingJob });
			objectCreator.StoreJobIds(results.Select(j => j.Id));

			Assert.AreEqual(2, results.Count);

			var rereadExisting = TestContext.Api.Jobs.Read(existingJob.Id);
			Assert.AreEqual("Updated via CreateOrUpdate", rereadExisting.Description);

			var rereadNew = TestContext.Api.Jobs.Read(results.Single(r => r.Id != existingJob.Id).Id);
			Assert.IsNotNull(rereadNew);
			Assert.AreEqual($"{prefix}_Job_New", rereadNew.Name);
		}

		[TestMethod]
		public void CreateOnExistingJobThrowsInvalidOperation()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			};

			job = objectCreator.CreateJob(job);

			Assert.ThrowsException<InvalidOperationException>(() => TestContext.Api.Jobs.Create(job));
		}

		[TestMethod]
		public void UpdateOnNewJobThrowsInvalidOperation()
		{
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = DateTime.UtcNow,
				End = DateTime.UtcNow.AddMinutes(5),
				PreRollStart = DateTime.UtcNow,
				PostRollEnd = DateTime.UtcNow.AddMinutes(5),
			};

			Assert.ThrowsException<InvalidOperationException>(() => TestContext.Api.Jobs.Update(job));
		}

		[TestMethod]
		public void CreateWithUserDefinedIdAlreadyInUseThrowsException()
		{
			var id = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var first = new Job(id)
			{
				Name = $"{id}_Job_1",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			};
			objectCreator.CreateJob(first);

			var second = new Job(id)
			{
				Name = $"{id}_Job_2",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			};

			try
			{
				objectCreator.CreateJob(second);
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobIdInUseError>().SingleOrDefault();
				Assert.IsNotNull(error, "Expected JobIdInUseError.");
				Assert.AreEqual(id, error.Id);
				return;
			}

			Assert.Fail("Expected MediaOpsException was not thrown.");
		}

		[TestMethod]
		public void CreateBulkWithDuplicateIdsThrowsException()
		{
			var id = Guid.NewGuid();

			var job1 = new Job(id)
			{
				Name = $"{id}_Job_1",
				Start = DateTime.UtcNow,
				End = DateTime.UtcNow.AddMinutes(5),
				PreRollStart = DateTime.UtcNow,
				PostRollEnd = DateTime.UtcNow.AddMinutes(5),
			};

			var job2 = new Job(id)
			{
				Name = $"{id}_Job_2",
				Start = DateTime.UtcNow,
				End = DateTime.UtcNow.AddMinutes(5),
				PreRollStart = DateTime.UtcNow,
				PostRollEnd = DateTime.UtcNow.AddMinutes(5),
			};

			try
			{
				objectCreator.CreateJobs(new[] { job1, job2 });
			}
			catch (MediaOpsBulkException<Guid> ex)
			{
				Assert.IsTrue(ex.Result.TraceDataPerItem.TryGetValue(id, out var traceData), "No trace data for duplicate ID.");
				var duplicateErrors = traceData.ErrorData.OfType<JobDuplicateIdError>().ToList();
				Assert.AreEqual(2, duplicateErrors.Count);
				Assert.IsTrue(duplicateErrors.All(e => e.Id == id));
				return;
			}

			Assert.Fail("Expected MediaOpsBulkException was not thrown.");
		}

		[TestMethod]
		public void CreateWithNameExceedingMaxLengthThrowsException()
		{
			var job = new Job
			{
				Name = new string('a', 151),
				Start = DateTime.UtcNow,
				End = DateTime.UtcNow.AddMinutes(5),
				PreRollStart = DateTime.UtcNow,
				PostRollEnd = DateTime.UtcNow.AddMinutes(5),
			};

			try
			{
				objectCreator.CreateJob(job);
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobInvalidNameError>().SingleOrDefault();
				Assert.IsNotNull(error, "Expected JobInvalidNameError.");
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(job.Name, error.Name);
				return;
			}

			Assert.Fail("Expected MediaOpsException was not thrown.");
		}

		[TestMethod]
		public void CreateWithWhiteSpacesAsNameThrowsException()
		{
			var job = new Job(new JobData
			{
				Key = $"{Guid.NewGuid()}_Key",
			})
			{
				Name = "   ",
				Start = DateTime.UtcNow,
				End = DateTime.UtcNow.AddMinutes(5),
				PreRollStart = DateTime.UtcNow,
				PostRollEnd = DateTime.UtcNow.AddMinutes(5),
			};

			try
			{
				objectCreator.CreateJob(job);
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobInvalidNameError>().SingleOrDefault();
				Assert.IsNotNull(error, "Expected JobInvalidNameError.");
				Assert.AreEqual(job.Id, error.Id);
				return;
			}

			Assert.Fail("Expected MediaOpsException was not thrown.");
		}

		[TestMethod]
		public void CreateWithEmptyNameReplacesNameByKey()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();
			var job = new Job(new JobData
			{
				Key = $"{Guid.NewGuid()}_Key",
			})
			{
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			};

			var createdJob = objectCreator.CreateJob(job);
			Assert.IsNotNull(createdJob);
			Assert.AreEqual(job.Key, createdJob.Key);
			Assert.AreEqual(job.Key, createdJob.Name);
		}

		[TestMethod]
		public void CreateWithKeyExceedingMaxLengthThrowsException()
		{
			var job = new Job(new JobData
			{
				Key = new string('a', 151),
			})
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = DateTime.UtcNow,
				End = DateTime.UtcNow.AddMinutes(5),
				PreRollStart = DateTime.UtcNow,
				PostRollEnd = DateTime.UtcNow.AddMinutes(5),
			};

			try
			{
				objectCreator.CreateJob(job);
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobInvalidKeyError>().SingleOrDefault();
				Assert.IsNotNull(error, "Expected JobInvalidKeyError.");
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(job.Key, error.Key);
				return;
			}

			Assert.Fail("Expected MediaOpsException was not thrown.");
		}

		[TestMethod]
		public void CreateWithSubSecondStartTimeThrowsException()
		{
			var start = new DateTimeOffset(2024, 1, 1, 12, 0, 0, 500, TimeSpan.Zero); // 500ms
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = start,
				End = start.AddMinutes(5),
				PreRollStart = start,
				PostRollEnd = start.AddMinutes(5),
			};

			try
			{
				objectCreator.CreateJob(job);
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobInvalidStartTimeError>().SingleOrDefault();
				Assert.IsNotNull(error, "Expected JobInvalidStartTimeError.");
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(start, error.Start);
				return;
			}

			Assert.Fail("Expected MediaOpsException was not thrown.");
		}

		[TestMethod]
		public void CreateWithSubSecondEndTimeThrowsException()
		{
			var start = new DateTimeOffset(2024, 1, 1, 12, 0, 0, TimeSpan.Zero);
			var end = new DateTimeOffset(2024, 1, 1, 12, 5, 0, 750, TimeSpan.Zero); // 750ms
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = start,
				End = end,
				PreRollStart = start,
				PostRollEnd = end,
			};

			try
			{
				objectCreator.CreateJob(job);
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobInvalidEndTimeError>().SingleOrDefault();
				Assert.IsNotNull(error, "Expected JobInvalidEndTimeError.");
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(end, error.End);
				return;
			}

			Assert.Fail("Expected MediaOpsException was not thrown.");
		}

		[TestMethod]
		public void CreateWithPreRollStartNotMultipleOfSecondsThrowsException()
		{
			var start = DateTime.UtcNow.RoundToNextSecond();
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = start,
				End = start.AddMinutes(5),
				PreRollStart = start.AddMilliseconds(-1500), // 1.5 seconds before start — sub-second precision
				PostRollEnd = start.AddMinutes(5),
			};

			try
			{
				objectCreator.CreateJob(job);
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobInvalidPreRollError>().SingleOrDefault();
				Assert.IsNotNull(error, "Expected JobInvalidPreRollError.");
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(job.PreRollStart, error.PreRollStart);
				return;
			}

			Assert.Fail("Expected MediaOpsException was not thrown.");
		}

		[TestMethod]
		public void CreateWithPostRollEndNotMultipleOfSecondsThrowsException()
		{
			var start = DateTime.UtcNow.RoundToNextSecond();
			var end = start.AddMinutes(5);
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = start,
				End = end,
				PreRollStart = start,
				PostRollEnd = end.AddMilliseconds(1500), // 1.5 seconds after end — sub-second precision
			};

			try
			{
				objectCreator.CreateJob(job);
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobInvalidPostRollError>().SingleOrDefault();
				Assert.IsNotNull(error, "Expected JobInvalidPostRollError.");
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(job.PostRollEnd, error.PostRollEnd);
				return;
			}

			Assert.Fail("Expected MediaOpsException was not thrown.");
		}

		[TestMethod]
		public void CreateWithEndBeforeStartThrowsException()
		{
			var start = DateTime.UtcNow;
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = start,
				End = start.AddMinutes(-5),
				PreRollStart = start,
				PostRollEnd = start.AddMinutes(-5),
			};

			try
			{
				objectCreator.CreateJob(job);
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobInvalidTimingError>().SingleOrDefault();
				Assert.IsNotNull(error, "Expected JobInvalidTimingError.");
				Assert.AreEqual(job.Id, error.Id);
				return;
			}

			Assert.Fail("Expected MediaOpsException was not thrown.");
		}

		[TestMethod]
		public void CreateWithDescriptionExceedingMaxSizeThrowsException()
		{
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Description = new string('a', 32767),
				Start = DateTime.UtcNow,
				End = DateTime.UtcNow.AddMinutes(5),
				PreRollStart = DateTime.UtcNow,
				PostRollEnd = DateTime.UtcNow.AddMinutes(5),
			};

			try
			{
				objectCreator.CreateJob(job);
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobInvalidDescriptionError>().SingleOrDefault();
				Assert.IsNotNull(error, "Expected JobInvalidDescriptionError.");
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(job.Description, error.Description);
				return;
			}

			Assert.Fail("Expected MediaOpsException was not thrown.");
		}

		[TestMethod]
		public void CreateWithNotesExceedingMaxSizeThrowsException()
		{
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Notes = new string('a', 32767),
				Start = DateTime.UtcNow,
				End = DateTime.UtcNow.AddMinutes(5),
				PreRollStart = DateTime.UtcNow,
				PostRollEnd = DateTime.UtcNow.AddMinutes(5),
			};

			try
			{
				objectCreator.CreateJob(job);
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobInvalidNotesError>().SingleOrDefault();
				Assert.IsNotNull(error, "Expected JobInvalidNotesError.");
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(job.Notes, error.Notes);
				return;
			}

			Assert.Fail("Expected MediaOpsException was not thrown.");
		}

		[TestMethod]
		public void CreateWithPreRollStartAfterStartThrowsException()
		{
			var start = DateTime.UtcNow.RoundToNextSecond();
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = start,
				End = start.AddMinutes(5),
				PreRollStart = start.AddSeconds(1), // after the start time — invalid
				PostRollEnd = start.AddMinutes(5),
			};

			try
			{
				objectCreator.CreateJob(job);
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobInvalidPreRollError>().SingleOrDefault();
				Assert.IsNotNull(error, "Expected JobInvalidPreRollError.");
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(job.PreRollStart, error.PreRollStart);
				Assert.AreEqual(job.Start, error.Start);
				return;
			}

			Assert.Fail("Expected MediaOpsException was not thrown.");
		}

		[TestMethod]
		public void CreateWithPostRollEndBeforeEndThrowsException()
		{
			var start = DateTime.UtcNow.RoundToNextSecond();
			var end = start.AddMinutes(5);
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = start,
				End = end,
				PreRollStart = start,
				PostRollEnd = end.AddSeconds(-1), // before the end time — invalid
			};

			try
			{
				objectCreator.CreateJob(job);
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobInvalidPostRollError>().SingleOrDefault();
				Assert.IsNotNull(error, "Expected JobInvalidPostRollError.");
				Assert.AreEqual(job.Id, error.Id);
				Assert.AreEqual(job.PostRollEnd, error.PostRollEnd);
				Assert.AreEqual(job.End, error.End);
				return;
			}

			Assert.Fail("Expected MediaOpsException was not thrown.");
		}

		[TestMethod]
		public void CreateWithMissingStartThrowsException()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				// Start intentionally left unset (default).
				End = currentTime.AddMinutes(5),
				PostRollEnd = currentTime.AddMinutes(5),
			};

			try
			{
				objectCreator.CreateJob(job);
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobInvalidStartTimeError>().SingleOrDefault();
				Assert.IsNotNull(error, "Expected JobInvalidStartTimeError.");
				Assert.AreEqual(job.Id, error.Id);
				return;
			}

			Assert.Fail("Expected MediaOpsException was not thrown.");
		}

		[TestMethod]
		public void CreateWithMissingEndThrowsException()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = currentTime,
				// End intentionally left unset (default).
				PreRollStart = currentTime,
			};

			try
			{
				objectCreator.CreateJob(job);
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobInvalidEndTimeError>().SingleOrDefault();
				Assert.IsNotNull(error, "Expected JobInvalidEndTimeError.");
				Assert.AreEqual(job.Id, error.Id);
				return;
			}

			Assert.Fail("Expected MediaOpsException was not thrown.");
		}

		[TestMethod]
		public void CreateWithMissingPreRollStartThrowsException()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				// PreRollStart intentionally left unset (default).
				PostRollEnd = currentTime.AddMinutes(5),
			};

			try
			{
				objectCreator.CreateJob(job);
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobInvalidPreRollError>().SingleOrDefault();
				Assert.IsNotNull(error, "Expected JobInvalidPreRollError.");
				Assert.AreEqual(job.Id, error.Id);
				return;
			}

			Assert.Fail("Expected MediaOpsException was not thrown.");
		}

		[TestMethod]
		public void CreateWithMissingPostRollEndThrowsException()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				// PostRollEnd intentionally left unset (default).
			};

			try
			{
				objectCreator.CreateJob(job);
			}
			catch (MediaOpsException ex)
			{
				var error = ex.TraceData.ErrorData.OfType<JobInvalidPostRollError>().SingleOrDefault();
				Assert.IsNotNull(error, "Expected JobInvalidPostRollError.");
				Assert.AreEqual(job.Id, error.Id);
				return;
			}

			Assert.Fail("Expected MediaOpsException was not thrown.");
		}

		[TestMethod]
		public void CreateWithPreRollStartEqualToStartAndPostRollEndEqualToEndSucceeds()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			};

			job = objectCreator.CreateJob(job);

			var read = TestContext.Api.Jobs.Read(job.Id);
			Assert.IsNotNull(read);
			Assert.AreEqual(TimeSpan.Zero, read.PreRollDuration);
			Assert.AreEqual(TimeSpan.Zero, read.PostRollDuration);
			Assert.AreEqual(read.Start, read.PreRollStart);
			Assert.AreEqual(read.End, read.PostRollEnd);
		}

		[TestMethod]
		public void CreateWithPreRollAndPostRollPersistsDurations()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime.AddSeconds(-30),
				PostRollEnd = currentTime.AddMinutes(5).AddSeconds(45),
			};

			job = objectCreator.CreateJob(job);

			var read = TestContext.Api.Jobs.Read(job.Id);
			Assert.IsNotNull(read);
			Assert.AreEqual(TimeSpan.FromSeconds(30), read.PreRollDuration);
			Assert.AreEqual(TimeSpan.FromSeconds(45), read.PostRollDuration);
		}

		[TestMethod]
		public void DeleteByIdRemovesJob()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			};
			job = objectCreator.CreateJob(job);

			TestContext.Api.Jobs.Delete(job.Id);

			Assert.IsNull(TestContext.Api.Jobs.Read(job.Id));
		}

		[TestMethod]
		public void DeleteBulkByIdsRemovesJobs()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job1 = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_Job_1",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			});

			var job2 = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_Job_2",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			});

			TestContext.Api.Jobs.Delete(new[] { job1.Id, job2.Id });

			Assert.IsNull(TestContext.Api.Jobs.Read(job1.Id));
			Assert.IsNull(TestContext.Api.Jobs.Read(job2.Id));
		}

		[TestMethod]
		public void DeleteUnknownIdDoesNotThrow()
		{
			try
			{
				TestContext.Api.Jobs.Delete(Guid.NewGuid());
			}
			catch (Exception ex)
			{
				Assert.Fail($"Expected no exception when deleting unknown job ID, but got: {ex}");
			}
		}

		[TestMethod]
		public void ReadByIdsReturnsRequestedJobs()
		{
			var prefix = Guid.NewGuid();
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job1 = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_Job_1",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			});

			var job2 = objectCreator.CreateJob(new Job
			{
				Name = $"{prefix}_Job_2",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			});

			var results = TestContext.Api.Jobs.Read(new[] { job1.Id, job2.Id }).ToList();

			Assert.AreEqual(2, results.Count);
			Assert.IsTrue(results.Any(j => j.Id == job1.Id));
			Assert.IsTrue(results.Any(j => j.Id == job2.Id));
		}

		[TestMethod]
		public void CreateWithOrganizationAndOwnerPersistsValues()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();
			var organizationId = Guid.NewGuid();
			var ownerId = Guid.NewGuid();

			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
				OrganizationId = organizationId,
				OwnerId = ownerId,
			};

			job = objectCreator.CreateJob(job);

			var read = TestContext.Api.Jobs.Read(job.Id);
			Assert.IsNotNull(read);
			Assert.AreEqual(organizationId, read.OrganizationId);
			Assert.AreEqual(ownerId, read.OwnerId);
		}

		[TestMethod]
		public void UpdateOrganizationAndOwnerPersistsValues()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();
			var job = objectCreator.CreateJob(new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			});

			var read = TestContext.Api.Jobs.Read(job.Id);
			var organizationId = Guid.NewGuid();
			var ownerId = Guid.NewGuid();
			read.OrganizationId = organizationId;
			read.OwnerId = ownerId;

			TestContext.Api.Jobs.Update(read);

			var reread = TestContext.Api.Jobs.Read(job.Id);
			Assert.IsNotNull(reread);
			Assert.AreEqual(organizationId, reread.OrganizationId);
			Assert.AreEqual(ownerId, reread.OwnerId);
		}

		[TestMethod]
		public void CreateWithContactsPersistsContactIds()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();
			var contact1 = Guid.NewGuid();
			var contact2 = Guid.NewGuid();

			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			};
			job.AddContact(contact1).AddContact(contact2);

			job = objectCreator.CreateJob(job);

			var read = TestContext.Api.Jobs.Read(job.Id);
			Assert.IsNotNull(read);
			Assert.AreEqual(2, read.ContactIds.Count);
			Assert.IsTrue(read.ContactIds.Contains(contact1));
			Assert.IsTrue(read.ContactIds.Contains(contact2));
		}

		[TestMethod]
		public void RemoveContactUpdatesContactIds()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();
			var contact1 = Guid.NewGuid();
			var contact2 = Guid.NewGuid();

			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			};
			job.AddContact(contact1).AddContact(contact2);
			job = objectCreator.CreateJob(job);

			var read = TestContext.Api.Jobs.Read(job.Id);
			read.RemoveContact(contact1);
			TestContext.Api.Jobs.Update(read);

			var reread = TestContext.Api.Jobs.Read(job.Id);
			Assert.IsNotNull(reread);
			Assert.AreEqual(1, reread.ContactIds.Count);
			Assert.IsFalse(reread.ContactIds.Contains(contact1));
			Assert.IsTrue(reread.ContactIds.Contains(contact2));
		}

		[TestMethod]
		public void AddContactWithEmptyGuidThrowsException()
		{
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = DateTime.UtcNow,
				End = DateTime.UtcNow.AddMinutes(5),
				PreRollStart = DateTime.UtcNow,
				PostRollEnd = DateTime.UtcNow.AddMinutes(5),
			};

			Assert.ThrowsException<ArgumentException>(() => job.AddContact(Guid.Empty));
		}

		[TestMethod]
		public void RemoveContactWithEmptyGuidThrowsException()
		{
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = DateTime.UtcNow,
				End = DateTime.UtcNow.AddMinutes(5),
				PreRollStart = DateTime.UtcNow,
				PostRollEnd = DateTime.UtcNow.AddMinutes(5),
			};

			Assert.ThrowsException<ArgumentException>(() => job.RemoveContact(Guid.Empty));
		}

		[TestMethod]
		public void AddContactIsIdempotentForDuplicateIds()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();
			var contact = Guid.NewGuid();

			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			};
			job.AddContact(contact).AddContact(contact);

			job = objectCreator.CreateJob(job);

			var read = TestContext.Api.Jobs.Read(job.Id);
			Assert.IsNotNull(read);
			Assert.AreEqual(1, read.ContactIds.Count);
			Assert.IsTrue(read.ContactIds.Contains(contact));
		}

		[TestMethod]
		public void CreateWithErrorsPersistsErrors()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			};
			job.AddError(new JobError("LIV101", "Pre-roll could not be started.")).AddError(new JobError("LIV102", "Pre-roll could not be stopped."));

			job = objectCreator.CreateJob(job);

			var read = TestContext.Api.Jobs.Read(job.Id);
			Assert.IsNotNull(read);
			Assert.AreEqual(2, read.Errors.Count);
			Assert.IsTrue(read.Errors.Contains(new JobError("LIV101", "Pre-roll could not be started.")));
			Assert.IsTrue(read.Errors.Contains(new JobError("LIV102", "Pre-roll could not be stopped.")));
		}

		[TestMethod]
		public void RemoveErrorUpdatesErrors()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			};
			job.AddError(new JobError("LIV101", "Pre-roll could not be started.")).AddError(new JobError("LIV102", "Pre-roll could not be stopped."));
			job = objectCreator.CreateJob(job);

			var read = TestContext.Api.Jobs.Read(job.Id);
			read.RemoveError("LIV101");
			TestContext.Api.Jobs.Update(read);

			var reread = TestContext.Api.Jobs.Read(job.Id);
			Assert.IsNotNull(reread);
			Assert.AreEqual(1, reread.Errors.Count);
			Assert.AreEqual("LIV102", reread.Errors.Single().Code);
			Assert.AreEqual("Pre-roll could not be stopped.", reread.Errors.Single().Message);
		}

		[TestMethod]
		public void UpdateClearsResolvedValidationErrorsButPreservesTransitionAndUnrelatedErrors()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(10),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(10),
			};

			foreach (var code in JobValidationError.MediaOpsOwnedErrorCodes)
			{
				job.AddError(new JobError(code, "existing"));
			}

			job.AddError(new JobError("LIV101", "unrelated"));
			job = objectCreator.CreateJob(job);
			job.Description = "trigger update";

			var updated = TestContext.Api.Jobs.Update(job);

			CollectionAssert.AreEquivalent(
				new[] { TransitionToTentativeJobValidationError.ErrorCode, StartActionsFailedJobValidationError.ErrorCode, "LIV101" },
				updated.Errors.Select(error => error.Code).ToArray());
		}

		[TestMethod]
		public void AddErrorWithExistingCodeUpdatesMessage()
		{
			var currentTime = DateTime.UtcNow.RoundToNextSecond();

			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = currentTime,
				End = currentTime.AddMinutes(5),
				PreRollStart = currentTime,
				PostRollEnd = currentTime.AddMinutes(5),
			};
			job.AddError(new JobError("LIV101", "Pre-roll could not be started.")).AddError(new JobError("LIV101", "Pre-roll failed."));

			job = objectCreator.CreateJob(job);

			var read = TestContext.Api.Jobs.Read(job.Id);
			Assert.IsNotNull(read);
			Assert.AreEqual(1, read.Errors.Count);
			Assert.AreEqual("Pre-roll failed.", read.Errors.Single().Message);
		}

		[TestMethod]
		public void AddErrorWithEmptyCodeThrowsException()
		{
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = DateTime.UtcNow,
				End = DateTime.UtcNow.AddMinutes(5),
				PreRollStart = DateTime.UtcNow,
				PostRollEnd = DateTime.UtcNow.AddMinutes(5),
			};

			Assert.ThrowsException<ArgumentException>(() => job.AddError(new JobError(String.Empty, "Some message.")));
		}

		[TestMethod]
		public void RemoveErrorWithEmptyCodeThrowsException()
		{
			var job = new Job
			{
				Name = $"{Guid.NewGuid()}_Job",
				Start = DateTime.UtcNow,
				End = DateTime.UtcNow.AddMinutes(5),
				PreRollStart = DateTime.UtcNow,
				PostRollEnd = DateTime.UtcNow.AddMinutes(5),
			};

			Assert.ThrowsException<ArgumentException>(() => job.RemoveError(String.Empty));
		}
	}
}
