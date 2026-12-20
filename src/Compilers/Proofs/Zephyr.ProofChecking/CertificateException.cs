using System;

namespace Zephyr.ProofChecking;

internal sealed class CertificateException(string message) : Exception(message);
