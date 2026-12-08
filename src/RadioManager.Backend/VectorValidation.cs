namespace RadioManager.Backend;

internal static class VectorValidation
{
    internal static void ValidateVector(float[] vector, int dimensions)
    {
        if (vector.Length != dimensions || vector.Any(v => !float.IsFinite(v)) || !vector.Any(v => v != 0))
            throw new InvalidDataException("Invalid embedding dimensions or non-finite/zero embedding.");
    }
}
