using System.Text.Json;
using Microsoft.Extensions.Options;
using TemplateName.Application.Common.Identity;
using TemplateName.Application.Common.Messaging;
using TemplateName.Modules.Auth.Application.Abstractions;
using TemplateName.Modules.Auth.Application.Mfa;
using TemplateName.Modules.Auth.Domain.Audit;
using TemplateName.Modules.Auth.Domain.Sessions;
using TemplateName.Modules.Auth.Domain.Users;
using TemplateName.Modules.Auth.Domain.Verification;
using TemplateName.SharedKernel;

namespace TemplateName.Modules.Auth.Application.Phone.Confirm;

/// <summary>
/// Makes the caller's pending number the account's verified number. The order is fixed:
/// <list type="number">
/// <item>The caller's user and live session (<see cref="CallerSession"/>); otherwise <c>UserErrors.NotFound</c>, answered as 401.</item>
/// <item>The caller's newest pending code; none is <see cref="PhoneErrors.InvalidCode"/>.</item>
/// <item>A try is claimed in one conditional statement before the code is compared (also the right code's), so parallel guesses never
/// get more than <c>Auth:Phone:MaxAttempts</c> comparisons of one code; a code whose tries are used up is refused unseen. The answer is
/// the same <see cref="PhoneErrors.InvalidCode"/> whatever the cause.</item>
/// <item>The right code is consumed in one conditional statement (of two simultaneous confirmations exactly one goes on), the number
/// becomes the user's, <c>auth.phone_number_verified</c> is audited, and one save commits it. When anything after the consume throws
/// (a conflict on the user's row, a timeout, a deadlock), the code is released again, best effort, so the user can confirm with it
/// before it expires, and the failure goes on.</item>
/// <item>When another account holds the number, <see cref="PhoneErrors.PhoneNumberTaken"/> without a save; when one verifies it between
/// that check and the save, the unique index refuses the save with the same answer. Either way the code stays used and the caller's
/// previous number stays.</item>
/// </list>
/// </summary>
internal sealed class ConfirmPhoneCommandHandler(
    IUserRepository users,
    ISessionRepository sessions,
    IPhoneVerificationCodeRepository codes,
    PhoneChangeEffects changeEffects,
    ICurrentUser currentUser,
    IAuthAuditWriter auditWriter,
    IUnitOfWork unitOfWork,
    IOptions<PhoneOptions> options,
    TimeProvider timeProvider) : ICommandHandler<ConfirmPhoneCommand>
{
    public async Task<Result> HandleAsync(ConfirmPhoneCommand command, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var caller = await CallerSession.ResolveAsync(currentUser, users, sessions, now, cancellationToken);
        if (caller.IsFailure)
        {
            return Result.Failure(caller.Error);
        }

        var (user, session) = caller.Value;
        var code = await codes.GetPendingAsync(user.Id, PhoneCodePurpose.Verify, now, cancellationToken);
        if (code is null)
        {
            return Result.Failure(PhoneErrors.InvalidCode);
        }

        // The try is claimed before the code is compared, so guesses arriving together get at most MaxAttempts comparisons of this code
        // between them; a code whose tries are used up is no code at all. Honouring the cancellation is safe: a request that stops
        // before the claim compares nothing.
        if (!await codes.TryClaimAttemptAsync(code.Id, options.Value.MaxAttempts, now, cancellationToken))
        {
            PhoneVerificationCode.SpendMatchCost(command.Code);
            return Result.Failure(PhoneErrors.InvalidCode);
        }

        if (!code.Matches(command.Code))
        {
            return Result.Failure(PhoneErrors.InvalidCode);
        }

        if (!await codes.TryConsumeAsync(code.Id, now, cancellationToken))
        {
            return Result.Failure(PhoneErrors.InvalidCode);
        }

        code.Consume(now);

        try
        {
            return await VerifyNumberAsync(user, session, code, now, cancellationToken);
        }
        catch
        {
            // The code was consumed in a statement of its own, before the save: a failure from here on (a conflict on the user's row, a
            // timeout, a deadlock, a cancelled request) would leave a spent code and no number. Best effort, with no cancellation so it
            // also runs for a cancelled request; the original failure goes on. A refusal (PhoneNumberTaken) is not a failure and does
            // not come here: its code stays used.
            await codes.TryReleaseAsync(code.Id, now, CancellationToken.None);
            throw;
        }
    }

    private async Task<Result> VerifyNumberAsync(User user, UserSession session, PhoneVerificationCode code, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Checked before the save, so only a true race reaches the unique index, whose refusal EF Core logs with the number in it.
        if (await users.IsPhoneNumberTakenAsync(code.PhoneNumber, user.Id, cancellationToken))
        {
            return Result.Failure(PhoneErrors.PhoneNumberTaken);
        }

        var change = user.VerifyPhoneNumber(code.PhoneNumber, now);
        var revokedSessionCount = await changeEffects.ApplyAsync(user, change, session.Id, now, cancellationToken);
        auditWriter.Record(AuthAuditLog.Create(
            AuthAuditEvents.PhoneNumberVerified,
            succeeded: true,
            now,
            userId: user.Id,
            sessionId: session.Id,
            details: JsonSerializer.Serialize(new { revokedSessionCount })));

        // One save: the number, the stamp, the sessions, the codes, the audit row and the outbox row of the change event; the unique
        // index decides a number another account verified first.
        return await unitOfWork.SaveChangesUnlessDuplicateAsync(UniqueIndexNames.UserPhoneNumber, cancellationToken)
            ? Result.Success()
            : Result.Failure(PhoneErrors.PhoneNumberTaken);
    }
}
