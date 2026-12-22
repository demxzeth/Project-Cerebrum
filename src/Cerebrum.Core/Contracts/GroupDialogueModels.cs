namespace Cerebrum.Core.Contracts;

public sealed record GroupDialogueParticipant(
    string NpcId,
    string DisplayName,
    string Role = "Villager",
    string? Gender = null,
    int? Age = null,
    nint ActorPtr = 0,
    string? VoiceName = null);

public sealed record GroupDialogueTurn(
    string SpeakerNpcId,
    string SpeakerName,
    string Text,
    DateTimeOffset TimestampUtc);

public sealed class GroupDialogueSession
{
    public string SessionId { get; set; } = Guid.NewGuid().ToString("N");
    public string Topic { get; set; } = string.Empty;
    public List<GroupDialogueParticipant> Participants { get; set; } = new();
    public List<GroupDialogueTurn> Turns { get; set; } = new();
    public DateTimeOffset StartedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedAtUtc { get; set; }
    public bool IsActive { get; set; } = true;
    public bool PlayerJoined { get; set; }
    public float CenterX { get; set; }
    public float CenterY { get; set; }
    public float CenterZ { get; set; }
    public float RadiusMeters { get; set; } = 12f;
}

public static class SpatialVoiceAttenuation
{
    /// <summary>
    /// Computes perceptual quadratic distance attenuation from <paramref name="fullVolumeRadius"/> (1.0)
    /// down to <paramref name="maxRadius"/> (0.0).
    /// </summary>
    public static float ComputeVolume(
        float distanceMeters,
        float fullVolumeRadius = 3f,
        float maxRadius = 25f)
    {
        if (!float.IsFinite(distanceMeters) || distanceMeters <= fullVolumeRadius)
        {
            return 1f;
        }

        if (maxRadius <= fullVolumeRadius || distanceMeters >= maxRadius)
        {
            return 0f;
        }

        float normalized = (distanceMeters - fullVolumeRadius) / (maxRadius - fullVolumeRadius);
        float linear = Math.Clamp(1f - normalized, 0f, 1f);
        return linear * linear;
    }

    public static float ComputeStereoPan(
        float playerX,
        float playerY,
        float playerYawDeg,
        float npcX,
        float npcY)
    {
        float dx = npcX - playerX;
        float dy = npcY - playerY;
        float lenSq = dx * dx + dy * dy;
        if (!float.IsFinite(lenSq) || lenSq < 1e-6f)
        {
            return 0f;
        }

        float invLen = 1f / MathF.Sqrt(lenSq);
        float dirX = dx * invLen;
        float dirY = dy * invLen;

        // UE XY convention: forward = (cos(yaw), sin(yaw)), right = (-sin(yaw), cos(yaw)).
        float yawRad = playerYawDeg * (MathF.PI / 180f);
        float rightX = -MathF.Sin(yawRad);
        float rightY = MathF.Cos(yawRad);

        float pan = dirX * rightX + dirY * rightY;
        return float.IsFinite(pan) ? Math.Clamp(pan, -1f, 1f) : 0f;
    }

    /// <summary>
    /// Formats a relative compass direction and distance (coordinates in UE centimeters, converted to meters)
    /// such as <c>"СВ • 12 м"</c> (RU) or <c>"NE • 12m"</c> (EN).
    /// </summary>
    public static string FormatCompassAndDistance(
        float playerX,
        float playerY,
        float playerYawDeg,
        float targetX,
        float targetY,
        bool russian)
    {
        float dx = targetX - playerX;
        float dy = targetY - playerY;
        float distanceMeters = float.IsFinite(dx) && float.IsFinite(dy)
            ? MathF.Sqrt(dx * dx + dy * dy) / 100f
            : 0f;
        int roundedDist = (int)MathF.Round(MathF.Max(0f, distanceMeters));

        if (distanceMeters < 1e-3f)
        {
            return russian ? $"{roundedDist} м" : $"{roundedDist}m";
        }

        float targetAngleDeg = MathF.Atan2(dy, dx) * (180f / MathF.PI);
        float relDeg = (targetAngleDeg - playerYawDeg) % 360f;
        if (relDeg < 0f)
        {
            relDeg += 360f;
        }

        int sector = (int)MathF.Round(relDeg / 45f) % 8;
        string[] dirs = russian
            ? ["С", "СВ", "В", "ЮВ", "Ю", "ЮЗ", "З", "СЗ"]
            : ["N", "NE", "E", "SE", "S", "SW", "W", "NW"];

        return russian
            ? $"{dirs[sector]} • {roundedDist} м"
            : $"{dirs[sector]} • {roundedDist}m";
    }
}
