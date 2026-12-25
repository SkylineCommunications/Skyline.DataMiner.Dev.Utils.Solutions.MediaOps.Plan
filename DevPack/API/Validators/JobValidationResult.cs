namespace Skyline.DataMiner.Solutions.MediaOps.Plan.API
{
	using System;
	using System.Collections.Generic;
	using System.Linq;

	/// <summary>Contains the errors produced while validating a job and synchronizes them to that job.</summary>
	public sealed class JobValidationResult
	{
		private readonly Dictionary<string, JobValidationError> errors = new Dictionary<string, JobValidationError>(StringComparer.Ordinal);
		private readonly HashSet<string> quarantinedNodeIds = new HashSet<string>(StringComparer.Ordinal);
		private readonly HashSet<string> elementUnavailableNodeIds = new HashSet<string>(StringComparer.Ordinal);

		internal JobValidationResult(Job job)
		{
			Job = job ?? throw new ArgumentNullException(nameof(job));
		}

		/// <summary>Gets the validated job.</summary>
		public Job Job { get; }

		/// <summary>Gets the errors produced by the validator.</summary>
		public IReadOnlyCollection<JobValidationError> Errors => errors.Values;

		/// <summary>Gets a value indicating whether validation produced errors.</summary>
		public bool HasErrors => errors.Count != 0;

		/// <summary>Gets the job node IDs whose resource usages are quarantined.</summary>
		public IReadOnlyCollection<string> QuarantinedNodeIds => quarantinedNodeIds;

		/// <summary>Gets the job node IDs whose resource is linked to an element that is paused, stopped, in error or no longer exists.</summary>
		public IReadOnlyCollection<string> ElementUnavailableNodeIds => elementUnavailableNodeIds;

		/// <summary>Determines whether validation produced the specified error code.</summary>
		public bool HasError(string errorCode)
		{
			if (String.IsNullOrWhiteSpace(errorCode))
			{
				throw new ArgumentException("Error code cannot be null or whitespace.", nameof(errorCode));
			}

			return errors.ContainsKey(errorCode);
		}

		/// <summary>Synchronizes validation errors and quarantined resource-node states to the job.</summary>
		/// <remarks>
		/// When the validation itself failed (<see cref="GenericJobValidationError"/>), only error codes the job doesn't have
		/// yet are added; existing errors and node flags are kept, as the validation couldn't establish that they changed.
		/// </remarks>
		/// <returns><see langword="true"/> when the job changed; otherwise, <see langword="false"/>.</returns>
		public bool SyncToJob()
		{
			var changed = false;
			var existingErrors = Job.Errors.ToDictionary(error => error.Code, StringComparer.Ordinal);
			var validationFailed = HasError(GenericJobValidationError.ErrorCode);

			foreach (var error in errors.Values)
			{
				if (!existingErrors.TryGetValue(error.Code, out var existing)
					|| (!existing.Equals(error) && (!validationFailed || error.Code == GenericJobValidationError.ErrorCode)))
				{
					Job.AddError(error);
					changed = true;
				}
			}

			if (validationFailed)
			{
				return SyncNodeErrorStates(node => node.HasError || quarantinedNodeIds.Contains(node.Id) || elementUnavailableNodeIds.Contains(node.Id)) || changed;
			}

			foreach (var error in existingErrors.Values.Where(error => JobValidationError.MediaOpsOwnedErrorCodes.Contains(error.Code) && !errors.ContainsKey(error.Code)))
			{
				Job.RemoveError(error.Code);
				changed = true;
			}

			// A node flagged for a start actions failure keeps its flag as long as that failure is kept on the job.
			var keepsStartActionsFailure = errors.ContainsKey(StartActionsFailedJobValidationError.ErrorCode);
			return SyncNodeErrorStates(node => quarantinedNodeIds.Contains(node.Id) || elementUnavailableNodeIds.Contains(node.Id) || (keepsStartActionsFailure && node.HasError)) || changed;
		}

		internal bool ClearResolvedErrorsFromUpdate()
		{
			if (HasError(GenericJobValidationError.ErrorCode))
			{
				return false;
			}

			var changed = false;
			var clearableCodes = JobValidationError.MediaOpsOwnedErrorCodes
				.Where(code => code != TransitionToTentativeJobValidationError.ErrorCode && code != StartActionsFailedJobValidationError.ErrorCode)
				.ToHashSet(StringComparer.Ordinal);
			foreach (var error in Job.Errors.Where(error => clearableCodes.Contains(error.Code) && !errors.ContainsKey(error.Code)).ToArray())
			{
				Job.RemoveError(error.Code);
				changed = true;
			}

			// The update rechecks the elements of the flagged nodes, so an existing J106 is replaced by the rechecked one,
			// which no longer lists the resources whose element recovered. A J106 is never added here.
			var existingElementError = Job.Errors.FirstOrDefault(error => error.Code == ResourceElementUnavailableJobValidationError.ErrorCode);
			if (existingElementError != null
				&& errors.TryGetValue(ResourceElementUnavailableJobValidationError.ErrorCode, out var recheckedElementError)
				&& !existingElementError.Equals(recheckedElementError))
			{
				Job.AddError(recheckedElementError);
				changed = true;
			}

			// An update only clears resolved states, so an unavailable element keeps an existing node error but does not
			// raise a new one; that is left to the validation (SyncToJob), which also reports the error on the job. A start
			// actions failure is never cleared by an update, so neither are the node errors it raised.
			var hasStartActionsFailure = Job.Errors.Any(error => error.Code == StartActionsFailedJobValidationError.ErrorCode);
			return SyncNodeErrorStates(node => quarantinedNodeIds.Contains(node.Id) || (node.HasError && (hasStartActionsFailure || elementUnavailableNodeIds.Contains(node.Id)))) || changed;
		}

		private bool SyncNodeErrorStates(Func<JobResourceNode, bool> hasError)
		{
			var changed = false;

			foreach (var node in Job.NodeGraph.Nodes.OfType<JobResourceNode>())
			{
				var expected = hasError(node);
				if (node.HasError != expected)
				{
					node.HasError = expected;
					changed = true;
				}
			}

			return changed;
		}

		internal void SetError(JobValidationError error)
		{
			if (error == null)
			{
				throw new ArgumentNullException(nameof(error));
			}

			errors[error.Code] = error;
		}

		internal void AddQuarantinedNodeId(string nodeId)
		{
			if (!String.IsNullOrEmpty(nodeId))
			{
				quarantinedNodeIds.Add(nodeId);
			}
		}

		internal void AddElementUnavailableNodeId(string nodeId)
		{
			if (!String.IsNullOrEmpty(nodeId))
			{
				elementUnavailableNodeIds.Add(nodeId);
			}
		}
	}
}