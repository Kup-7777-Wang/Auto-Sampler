using Autosampler.Domain.Sequences;

namespace Autosampler.Application.Common;

internal enum SequenceValidationCode { Required, InvalidFormat, Negative, OutOfRange, InvalidMethod }

internal sealed record SequenceValidationIssue(SequenceRow Row, string FieldKey, string FieldLabel,
    SequenceValidationCode Code, string Message, string Detail);
