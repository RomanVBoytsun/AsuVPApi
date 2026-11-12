using System.ComponentModel.DataAnnotations;

namespace AsuVPApi.Sample.Data;

/// <summary>
/// Запись телеметрии, поступающая от приборов учета.
/// </summary>
public class TelemetryRecord
{
    /// <summary>
    /// Непустой UUID сообщения, формируемый отправителем. При повторной отправке используйте тот же UUID.
    /// </summary>
    [Key]
    public Guid Id { get; set; }

    /// <summary>
    /// Идентификатор (серийный номер) прибора учета.
    /// </summary>
    [Required, MaxLength(128)]
    public string MeterId { get; set; } = string.Empty;

    /// <summary>
    /// Время снятия показания (в формате ISO 8601, UTC).
    /// </summary>
    public DateTimeOffset Timestamp { get; set; }

    /// <summary>
    /// Значение измеряемого параметра (например, кВт*ч).
    /// </summary>
    public double Value { get; set; }

    /// <summary>
    /// Время фактического получения записи сервером API (UTC).
    /// </summary>
    public DateTimeOffset ReceivedAt { get; set; } = DateTimeOffset.UtcNow;
}
