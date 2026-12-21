using System.Text.Json;
using Discovery.Core.Enums;

namespace Discovery.Core.DTOs.Portal;

public sealed record PortalTicketDto(
    Guid Id,
    Guid ClientId,
    Guid? SiteId,
    Guid? AgentId,
    Guid? DepartmentId,
    Guid? WorkflowStateId,
    string? WorkflowStateName,
    string? WorkflowStateColor,
    string Title,
    string Description,
    TicketPriority Priority,
    string? Category,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? ClosedAt,
    int? Rating = null,
    string? RatingFeedback = null,
    DateTime? RatedAt = null,
    Guid? TemplateId = null,
    string? TemplateName = null,
    string? SubmissionSnapshotMarkdown = null,
    Guid? RequesterClientUserId = null,
    string? RequesterAuthMethod = null);

public sealed record PortalTicketSiteOptionDto(
    Guid Id,
    string Name);

public sealed record PortalTicketDepartmentOptionDto(
    Guid Id,
    string Name,
    string? Description);

public sealed record PortalTicketOptionsResponseDto(
    IReadOnlyList<PortalTicketSiteOptionDto> Sites,
    IReadOnlyList<PortalTicketDepartmentOptionDto> Departments);

public sealed record PortalTicketTemplateDto(
    Guid Id,
    string Name,
    string? Title,
    string? Description,
    TicketPriority? Priority,
    string? Category,
    Guid? DepartmentId,
    string? QuestionsJson,
    string? CustomFieldDefaultsJson);

public sealed record PortalCreateTicketRequestDto(
    string Title,
    string Description,
    TicketPriority Priority = TicketPriority.Medium,
    string? Category = null,
    Guid? SiteId = null,
    Guid? DepartmentId = null,
    Guid? TemplateId = null,
    IReadOnlyDictionary<Guid, JsonElement>? CustomFieldValues = null,
    IReadOnlyDictionary<string, JsonElement>? TemplateAnswers = null);

public sealed record PortalAddCommentRequestDto(string Content);

public sealed record PortalAddCommentResponseDto(
    Guid Id,
    Guid CommentId,
    Guid TicketId,
    string Author,
    Guid? AuthorClientUserId,
    string? AuthorAuthMethod,
    string Content,
    bool IsInternal,
    DateTime CreatedAt);

public sealed record PortalReopenTicketRequestDto(string? Reason = null);

public sealed record PortalRateTicketRequestDto(int Rating, string? Feedback = null);

public sealed record PortalPresignedUploadRequestDto(
    string FileName,
    string ContentType,
    long SizeBytes);

public sealed record PortalPresignedUploadResponseDto(
    Guid AttachmentId,
    string ObjectKey,
    string UploadUrl,
    string HttpMethod = "PUT");

public sealed record PortalCompleteUploadRequestDto(
    Guid AttachmentId,
    string ObjectKey,
    string FileName,
    string ContentType,
    long SizeBytes);

public sealed record PortalApprovalItemDto(
    Guid Id,
    Guid TicketId,
    string? TicketTitle,
    string Title,
    string? Reason,
    string Status,
    string? RequestedByName,
    Guid? ApproverClientUserId,
    string? DecisionComment,
    bool PauseSla,
    bool BlockCloseUntilApproved,
    DateTime CreatedAt,
    DateTime? DecidedAt);

public sealed record PortalDecideApprovalRequestDto(
    bool Approved,
    string? Comment = null);

public sealed record PortalSendChatMessageRequestDto(
    string Body,
    IReadOnlyList<Guid>? AttachmentIds = null,
    Guid? ClientMessageId = null);
