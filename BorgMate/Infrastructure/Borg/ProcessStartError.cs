namespace BorgMate.Infrastructure.Borg;

/// <summary>Reason a requested program never started.</summary>
public enum ProcessStartError
{
    WorkingDirectoryMissing,
    PreparationFailed,
    ProgramUnavailable
}
