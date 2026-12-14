using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AppDataRebuilder
{
    /// <summary>自动查找模块中的一个候选目录。</summary>
    internal sealed class MlDirectoryCandidate
    {
        public MlDirectoryCandidate(
            string directoryPath,
            double textScore,
            double metadataScore,
            double score,
            bool matchedByRadar)
        {
            DirectoryPath = directoryPath;
            TextScore = textScore;
            MetadataScore = metadataScore;
            Score = score;
            MatchedByRadar = matchedByRadar;
        }

        public string DirectoryPath { get; }
        public double TextScore { get; }
        public double MetadataScore { get; }
        public double Score { get; }
        public bool MatchedByRadar { get; }

        public override string ToString()
            => $"{Score:P0}  {DirectoryPath}";
    }

    internal readonly record struct DirectoryPrediction(
        double TextScore,
        double MetadataScore,
        double Score);

    /// <summary>
    /// 纯 C# 的单隐藏层 MLP，用目录名文本判断目录是否像游戏/应用数据目录。
    /// 目录内容元数据作为置信度校正，不依赖 Python 或 ONNX。
    /// </summary>
    internal sealed class DirectoryMlpModel
    {
        public const int ModelVersion = 1;
        public const int TextFeatureCount = 128;
        public const int NameScalarCount = 8;
        public const int InputCount = TextFeatureCount + NameScalarCount;
        public const int HiddenCount = 20;
        public const double CandidateThreshold = 0.65;

        private const string TrainingResourceName = "AppDataRebuilder.steam_game_names.txt";
        private const int Seed = 20251214;
        private const int Epochs = 24;
        private const int BatchSize = 64;
        private const float LearningRate = 0.01f;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
        };

        private static readonly string[] NegativeSeedNames =
        {
            "Microsoft", "Windows", "Packages", "Adobe", "Google", "Mozilla",
            "NVIDIA", "Intel", "AMD", "Realtek", "Steam", "Discord", "Slack",
            "Code", "Temp", "Cache", "CrashDumps", "D3DSCache",
            "ConnectedDevicesPlatform", "MicrosoftEdge", "Office", "OneDrive",
            "Spotify", "Zoom", "Teams", "Programs", "LocalLow", "Roaming",
            "NVIDIA Corporation", "Sysinternals", "WindowsApps",
        };

        private static readonly string[] NegativeSuffixes =
        {
            "Cache", "Data", "Logs", "Settings", "Temp", "Update", "Backup",
            "Config", "Crash", "Runtime", "Storage", "Session",
        };

        private static readonly string[] NegativePrefixes =
        {
            "data", "cache", "config", "user", "system", "app", "local", "profile",
            "settings", "runtime", "storage", "session", "default", "service",
        };

        private static readonly string[] NegativeVendors =
        {
            "microsoft", "adobe", "google", "mozilla", "nvidia", "intel", "realtek",
            "oracle", "ibm", "autodesk", "jetbrains", "docker", "postman", "slack",
            "zoom", "spotify", "brave", "opera", "discord", "steam", "windows",
            "android", "apple", "samsung", "logitech", "razer", "corsair",
        };

        private static readonly string[] NegativeProducts =
        {
            "runtime", "desktop", "updater", "service", "cache", "settings",
            "profile", "storage", "telemetry", "helper", "client", "launcher",
            "installer", "manager", "driver", "audio", "video", "network",
            "security", "cloud", "sync", "support",
        };

        public int Version { get; set; } = ModelVersion;
        public int FeatureCount { get; set; } = InputCount;
        public int HiddenSize { get; set; } = HiddenCount;
        public string DataHash { get; set; } = string.Empty;
        public float[][] HiddenWeights { get; set; } = Array.Empty<float[]>();
        public float[] HiddenBias { get; set; } = Array.Empty<float>();
        public float[] OutputWeights { get; set; } = Array.Empty<float>();
        public float OutputBias { get; set; }
        public double Threshold { get; set; } = 0.5;
        public double ValidationAccuracy { get; set; }
        public int TrainingSamples { get; set; }
        public string TrainedUtc { get; set; } = string.Empty;

        /// <summary>加载模型；模型缺失或与当前名称数据不匹配时在后台线程训练并保存。</summary>
        public static DirectoryMlpModel? LoadOrTrain(CancellationToken cancellationToken)
        {
            var names = LoadTrainingNames();
            if (names.Count == 0)
                return null;

            var hash = ComputeDataHash(names);
            foreach (var path in GetModelPaths())
            {
                var loaded = TryLoad(path, hash);
                if (loaded is not null)
                    return loaded;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var model = Train(names, hash, cancellationToken);
            model.Save();
            return model;
        }

        public double PredictName(string folderName)
        {
            var input = BuildInputVector(folderName);
            return Forward(input);
        }

        public DirectoryPrediction PredictDirectory(string directoryPath, string folderName)
        {
            var textScore = PredictName(folderName);
            var metadataScore = DirectoryMetadataScorer.Score(directoryPath, folderName);

            // MLP 负责名称文本；目录内容只做有限校正，避免伪造的目录结构标签影响训练。
            var score = 0.82 * textScore + 0.18 * metadataScore;
            if (metadataScore >= 0.75)
                score += 0.05;
            else if (metadataScore <= 0.30)
                score -= 0.05;

            return new DirectoryPrediction(
                textScore,
                metadataScore,
                Math.Clamp(score, 0, 1));
        }

        private static DirectoryMlpModel Train(
            IReadOnlyList<string> names,
            string dataHash,
            CancellationToken cancellationToken)
        {
            var random = new Random(Seed);
            var examples = new List<TrainingExample>(names.Count * 2);

            foreach (var name in names)
            {
                cancellationToken.ThrowIfCancellationRequested();
                examples.Add(new TrainingExample(BuildInputVector(name), 1));
            }

            foreach (var negative in BuildNegatives(names, names.Count, random))
            {
                cancellationToken.ThrowIfCancellationRequested();
                examples.Add(new TrainingExample(BuildInputVector(negative), 0));
            }

            Shuffle(examples, random);

            var validationCount = Math.Max(1, examples.Count / 8);
            var validation = examples.GetRange(0, validationCount);
            var training = examples.GetRange(validationCount, examples.Count - validationCount);

            var hiddenWeights = CreateMatrix(HiddenCount, InputCount, random);
            var hiddenBias = new float[HiddenCount];
            var outputWeights = new float[HiddenCount];
            for (var hidden = 0; hidden < HiddenCount; hidden++)
                outputWeights[hidden] = (float)((random.NextDouble() * 2 - 1) * Math.Sqrt(2.0 / HiddenCount));

            var outputBias = 0f;
            var bestHiddenWeights = CloneMatrix(hiddenWeights);
            var bestHiddenBias = (float[])hiddenBias.Clone();
            var bestOutputWeights = (float[])outputWeights.Clone();
            var bestOutputBias = outputBias;
            var bestAccuracy = -1.0;
            var bestThreshold = 0.5;
            var staleEpochs = 0;

            var mHiddenWeights = CreateZeroMatrix(HiddenCount, InputCount);
            var vHiddenWeights = CreateZeroMatrix(HiddenCount, InputCount);
            var mHiddenBias = new float[HiddenCount];
            var vHiddenBias = new float[HiddenCount];
            var mOutputWeights = new float[HiddenCount];
            var vOutputWeights = new float[HiddenCount];
            var mOutputBias = 0f;
            var vOutputBias = 0f;
            var adamStep = 0;

            for (var epoch = 0; epoch < Epochs; epoch++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Shuffle(training, random);

                for (var start = 0; start < training.Count; start += BatchSize)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var count = Math.Min(BatchSize, training.Count - start);

                    var gHiddenWeights = CreateZeroMatrix(HiddenCount, InputCount);
                    var gHiddenBias = new float[HiddenCount];
                    var gOutputWeights = new float[HiddenCount];
                    var gOutputBias = 0f;

                    for (var index = 0; index < count; index++)
                    {
                        var example = training[start + index];
                        var input = example.Features;
                        var hiddenValues = new float[HiddenCount];
                        var preActivations = new float[HiddenCount];

                        for (var hidden = 0; hidden < HiddenCount; hidden++)
                        {
                            var value = hiddenBias[hidden];
                            var row = hiddenWeights[hidden];
                            for (var feature = 0; feature < InputCount; feature++)
                                value += row[feature] * input[feature];

                            preActivations[hidden] = value;
                            hiddenValues[hidden] = value > 0 ? value : 0;
                        }

                        var outputValue = 0.0;
                        for (var hidden = 0; hidden < HiddenCount; hidden++)
                            outputValue += outputWeights[hidden] * hiddenValues[hidden];

                        var probability = Sigmoid(outputValue + outputBias);
                        var outputGradient = (float)(probability - example.Label);

                        for (var hidden = 0; hidden < HiddenCount; hidden++)
                        {
                            gOutputWeights[hidden] += outputGradient * hiddenValues[hidden];
                            var hiddenGradient = outputGradient
                                * outputWeights[hidden]
                                * (preActivations[hidden] > 0 ? 1 : 0);

                            gHiddenBias[hidden] += hiddenGradient;
                            var row = gHiddenWeights[hidden];
                            for (var feature = 0; feature < InputCount; feature++)
                                row[feature] += hiddenGradient * input[feature];
                        }

                        gOutputBias += outputGradient;
                    }

                    var scale = 1.0f / count;
                    for (var hidden = 0; hidden < HiddenCount; hidden++)
                    {
                        var row = gHiddenWeights[hidden];
                        for (var feature = 0; feature < InputCount; feature++)
                            row[feature] *= scale;

                        gHiddenBias[hidden] *= scale;
                        gOutputWeights[hidden] *= scale;
                    }

                    gOutputBias *= scale;

                    adamStep++;
                    ApplyAdam(
                        hiddenWeights,
                        mHiddenWeights,
                        vHiddenWeights,
                        gHiddenWeights,
                        adamStep);
                    ApplyAdam(
                        hiddenBias,
                        mHiddenBias,
                        vHiddenBias,
                        gHiddenBias,
                        adamStep);
                    ApplyAdam(
                        outputWeights,
                        mOutputWeights,
                        vOutputWeights,
                        gOutputWeights,
                        adamStep);
                    ApplyAdam(
                        ref outputBias,
                        ref mOutputBias,
                        ref vOutputBias,
                        gOutputBias,
                        adamStep);
                }

                var accuracy = CalculateAccuracy(
                    validation,
                    hiddenWeights,
                    hiddenBias,
                    outputWeights,
                    outputBias,
                    0.5);
                var threshold = FindBestThreshold(
                    validation,
                    hiddenWeights,
                    hiddenBias,
                    outputWeights,
                    outputBias);

                if (accuracy > bestAccuracy)
                {
                    bestAccuracy = accuracy;
                    bestThreshold = threshold;
                    bestHiddenWeights = CloneMatrix(hiddenWeights);
                    bestHiddenBias = (float[])hiddenBias.Clone();
                    bestOutputWeights = (float[])outputWeights.Clone();
                    bestOutputBias = outputBias;
                    staleEpochs = 0;
                }
                else
                {
                    staleEpochs++;
                    if (staleEpochs >= 6)
                        break;
                }

                // 返回最佳权重前不再使用验证集调整，只保留副本。
            }

            return new DirectoryMlpModel
            {
                Version = ModelVersion,
                FeatureCount = InputCount,
                HiddenSize = HiddenCount,
                DataHash = dataHash,
                HiddenWeights = bestHiddenWeights,
                HiddenBias = bestHiddenBias,
                OutputWeights = bestOutputWeights,
                OutputBias = bestOutputBias,
                Threshold = bestThreshold,
                ValidationAccuracy = Math.Max(0, bestAccuracy),
                TrainingSamples = examples.Count,
                TrainedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            };
        }

        private static void ApplyAdam(
            float[][] parameter,
            float[][] momentum,
            float[][] velocity,
            float[][] gradient,
            int step)
        {
            const float beta1 = 0.9f;
            const float beta2 = 0.999f;
            const float epsilon = 1e-8f;
            var correction1 = 1 - MathF.Pow(beta1, step);
            var correction2 = 1 - MathF.Pow(beta2, step);

            for (var row = 0; row < parameter.Length; row++)
            {
                for (var column = 0; column < parameter[row].Length; column++)
                {
                    var g = gradient[row][column];
                    momentum[row][column] = beta1 * momentum[row][column] + (1 - beta1) * g;
                    velocity[row][column] = beta2 * velocity[row][column] + (1 - beta2) * g * g;
                    var mHat = momentum[row][column] / correction1;
                    var vHat = velocity[row][column] / correction2;
                    parameter[row][column] -= LearningRate * mHat / (MathF.Sqrt(vHat) + epsilon);
                }
            }
        }

        private static void ApplyAdam(
            float[] parameter,
            float[] momentum,
            float[] velocity,
            float[] gradient,
            int step)
        {
            const float beta1 = 0.9f;
            const float beta2 = 0.999f;
            const float epsilon = 1e-8f;
            var correction1 = 1 - MathF.Pow(beta1, step);
            var correction2 = 1 - MathF.Pow(beta2, step);

            for (var index = 0; index < parameter.Length; index++)
            {
                var g = gradient[index];
                momentum[index] = beta1 * momentum[index] + (1 - beta1) * g;
                velocity[index] = beta2 * velocity[index] + (1 - beta2) * g * g;
                var mHat = momentum[index] / correction1;
                var vHat = velocity[index] / correction2;
                parameter[index] -= LearningRate * mHat / (MathF.Sqrt(vHat) + epsilon);
            }
        }

        private static void ApplyAdam(
            ref float parameter,
            ref float momentum,
            ref float velocity,
            float gradient,
            int step)
        {
            const float beta1 = 0.9f;
            const float beta2 = 0.999f;
            const float epsilon = 1e-8f;
            var correction1 = 1 - MathF.Pow(beta1, step);
            var correction2 = 1 - MathF.Pow(beta2, step);
            momentum = beta1 * momentum + (1 - beta1) * gradient;
            velocity = beta2 * velocity + (1 - beta2) * gradient * gradient;
            var mHat = momentum / correction1;
            var vHat = velocity / correction2;
            parameter -= LearningRate * mHat / (MathF.Sqrt(vHat) + epsilon);
        }

        private static double CalculateAccuracy(
            IReadOnlyList<TrainingExample> examples,
            float[][] hiddenWeights,
            float[] hiddenBias,
            float[] outputWeights,
            float outputBias,
            double threshold)
        {
            if (examples.Count == 0)
                return 0;

            var correct = 0;
            foreach (var example in examples)
            {
                var probability = PredictProbability(
                    example.Features,
                    hiddenWeights,
                    hiddenBias,
                    outputWeights,
                    outputBias);
                if ((probability >= threshold) == (example.Label >= 0.5))
                    correct++;
            }

            return (double)correct / examples.Count;
        }

        private static double FindBestThreshold(
            IReadOnlyList<TrainingExample> examples,
            float[][] hiddenWeights,
            float[] hiddenBias,
            float[] outputWeights,
            float outputBias)
        {
            var bestF1 = -1.0;
            var bestThreshold = 0.5;

            for (var threshold = 0.20; threshold <= 0.80; threshold += 0.02)
            {
                var truePositive = 0;
                var falsePositive = 0;
                var falseNegative = 0;

                foreach (var example in examples)
                {
                    var probability = PredictProbability(
                        example.Features,
                        hiddenWeights,
                        hiddenBias,
                        outputWeights,
                        outputBias);
                    var predicted = probability >= threshold;
                    var actual = example.Label >= 0.5;

                    if (predicted && actual)
                        truePositive++;
                    else if (predicted)
                        falsePositive++;
                    else if (actual)
                        falseNegative++;
                }

                var precision = truePositive + falsePositive == 0
                    ? 0
                    : (double)truePositive / (truePositive + falsePositive);
                var recall = truePositive + falseNegative == 0
                    ? 0
                    : (double)truePositive / (truePositive + falseNegative);
                var f1 = precision + recall == 0
                    ? 0
                    : 2 * precision * recall / (precision + recall);

                if (f1 > bestF1)
                {
                    bestF1 = f1;
                    bestThreshold = threshold;
                }
            }

            return bestThreshold;
        }

        private static double PredictProbability(
            float[] input,
            float[][] hiddenWeights,
            float[] hiddenBias,
            float[] outputWeights,
            float outputBias)
        {
            var output = outputBias;
            for (var hidden = 0; hidden < hiddenWeights.Length; hidden++)
            {
                var value = hiddenBias[hidden];
                var row = hiddenWeights[hidden];
                for (var feature = 0; feature < input.Length; feature++)
                    value += row[feature] * input[feature];

                if (value > 0)
                    output += outputWeights[hidden] * value;
            }

            return Sigmoid(output);
        }

        private double Forward(float[] input)
        {
            if (HiddenWeights.Length != HiddenCount
                || HiddenBias.Length != HiddenCount
                || OutputWeights.Length != HiddenCount)
            {
                return 0;
            }

            var output = OutputBias;
            for (var hidden = 0; hidden < HiddenCount; hidden++)
            {
                var value = HiddenBias[hidden];
                var row = HiddenWeights[hidden];
                for (var feature = 0; feature < InputCount; feature++)
                    value += row[feature] * input[feature];

                if (value > 0)
                    output += OutputWeights[hidden] * value;
            }

            return Sigmoid(output);
        }

        private static double Sigmoid(double value)
        {
            if (value >= 0)
                return 1.0 / (1.0 + Math.Exp(-value));

            var exponent = Math.Exp(value);
            return exponent / (1.0 + exponent);
        }

        private static float[] BuildInputVector(string folderName)
        {
            var vector = new float[InputCount];
            var normalized = NormalizeName(folderName);
            var padded = "^" + normalized + "$";

            for (var length = 2; length <= 4; length++)
            {
                for (var start = 0; start + length <= padded.Length; start++)
                {
                    var bucket = (int)(HashNgram(padded.AsSpan(start, length)) % TextFeatureCount);
                    vector[bucket] += 1.0f / length;
                }
            }

            var norm = 0.0;
            for (var index = 0; index < TextFeatureCount; index++)
                norm += vector[index] * vector[index];

            if (norm > 0)
            {
                var scale = (float)(1.0 / Math.Sqrt(norm));
                for (var index = 0; index < TextFeatureCount; index++)
                    vector[index] *= scale;
            }

            var scalars = BuildNameScalars(folderName, normalized);
            for (var index = 0; index < NameScalarCount; index++)
                vector[TextFeatureCount + index] = scalars[index];

            return vector;
        }

        private static float[] BuildNameScalars(string originalName, string normalized)
        {
            var result = new float[NameScalarCount];
            if (normalized.Length == 0)
                return result;

            result[0] = Clamp01(normalized.Length / 40.0f);
            var tokens = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            result[1] = Clamp01(tokens.Length / 6.0f);

            var alphanumeric = 0;
            var digits = 0;
            var vowels = 0;
            var uppercase = 0;

            foreach (var character in originalName)
            {
                if (char.IsLetterOrDigit(character))
                {
                    alphanumeric++;
                    if (char.IsDigit(character))
                        digits++;
                    else if ("aeiou".IndexOf(char.ToLowerInvariant(character)) >= 0)
                        vowels++;
                }

                if (char.IsUpper(character))
                    uppercase++;
            }

            result[2] = alphanumeric == 0 ? 0 : (float)digits / alphanumeric;
            result[3] = alphanumeric == 0 ? 0 : (float)vowels / alphanumeric;
            result[4] = Clamp01(tokens.Length <= 1 ? 0 : (tokens.Length - 1) / 8.0f);
            result[5] = originalName.Length == 0
                ? 0
                : Clamp01((float)uppercase / originalName.Length);

            result[6] = normalized.EndsWith("demo", StringComparison.Ordinal)
                || normalized.EndsWith("beta", StringComparison.Ordinal)
                || normalized.EndsWith("test", StringComparison.Ordinal)
                ? 1
                : 0;

            result[7] = normalized.Contains("game", StringComparison.Ordinal)
                || normalized.Contains("games", StringComparison.Ordinal)
                || normalized.Contains("studio", StringComparison.Ordinal)
                || normalized.Contains("entertainment", StringComparison.Ordinal)
                ? 1
                : 0;

            return result;
        }

        internal static string NormalizeName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return string.Empty;

            var normalized = name.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
            var builder = new StringBuilder(normalized.Length);

            foreach (var character in normalized)
            {
                if (char.IsLetterOrDigit(character))
                {
                    builder.Append(character);
                }
                else if (builder.Length > 0 && builder[^1] != ' ')
                {
                    builder.Append(' ');
                }
            }

            return builder.ToString().Trim();
        }

        private static uint HashNgram(ReadOnlySpan<char> text)
        {
            var hash = 2166136261u;
            foreach (var character in text)
            {
                hash ^= character;
                hash *= 16777619u;
            }

            return hash;
        }

        private static float Clamp01(float value)
            => Math.Clamp(value, 0, 1);

        private static float[][] CreateMatrix(int rows, int columns, Random random)
        {
            var matrix = new float[rows][];
            for (var row = 0; row < rows; row++)
            {
                matrix[row] = new float[columns];
                for (var column = 0; column < columns; column++)
                {
                    matrix[row][column] = (float)((random.NextDouble() * 2 - 1)
                        * Math.Sqrt(2.0 / columns));
                }
            }

            return matrix;
        }

        private static float[][] CreateZeroMatrix(int rows, int columns)
        {
            var matrix = new float[rows][];
            for (var row = 0; row < rows; row++)
                matrix[row] = new float[columns];
            return matrix;
        }

        private static float[][] CloneMatrix(float[][] source)
            => source.Select(row => (float[])row.Clone()).ToArray();

        private static void Shuffle<T>(IList<T> values, Random random)
        {
            for (var index = values.Count - 1; index > 0; index--)
            {
                var other = random.Next(index + 1);
                (values[index], values[other]) = (values[other], values[index]);
            }
        }

        private static List<string> LoadTrainingNames()
        {
            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using var stream = typeof(DirectoryMlpModel).Assembly
                .GetManifestResourceStream(TrainingResourceName);
            if (stream is null)
                return names;

            using var reader = new StreamReader(stream, new UTF8Encoding(false), true);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                var name = line.Trim();
                if (name.Length == 0)
                    continue;

                var key = NormalizeName(name);
                if (key.Length > 0 && seen.Add(key))
                    names.Add(name);
            }

            return names;
        }

        private static IReadOnlyList<string> BuildNegatives(
            IReadOnlyList<string> positives,
            int count,
            Random random)
        {
            var positiveKeys = positives
                .Select(NormalizeName)
                .Where(key => key.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var negatives = new List<string>(count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Add(string candidate)
            {
                var key = NormalizeName(candidate);
                if (key.Length == 0 || positiveKeys.Contains(key) || !seen.Add(key))
                    return;

                negatives.Add(candidate);
            }

            foreach (var seed in NegativeSeedNames)
            {
                Add(seed);
                foreach (var suffix in NegativeSuffixes)
                    Add(seed + " " + suffix);
            }

            var attempts = 0;
            while (negatives.Count < count && attempts < count * 30)
            {
                attempts++;
                var mode = random.Next(5);
                string candidate;

                switch (mode)
                {
                    case 0:
                        candidate = NegativePrefixes[random.Next(NegativePrefixes.Length)]
                            + "_"
                            + RandomToken(random, 6 + random.Next(10));
                        break;
                    case 1:
                        candidate = "com."
                            + NegativeVendors[random.Next(NegativeVendors.Length)]
                            + "."
                            + NegativeProducts[random.Next(NegativeProducts.Length)];
                        break;
                    case 2:
                        candidate = NegativeVendors[random.Next(NegativeVendors.Length)]
                            + " "
                            + NegativeProducts[random.Next(NegativeProducts.Length)];
                        break;
                    case 3:
                        candidate = RandomToken(random, 8 + random.Next(14));
                        break;
                    default:
                        candidate = NegativeSeedNames[random.Next(NegativeSeedNames.Length)]
                            + " "
                            + NegativeProducts[random.Next(NegativeProducts.Length)];
                        break;
                }

                Add(candidate);
            }

            var fallback = 0;
            while (negatives.Count < count)
                Add("negative_" + fallback++);

            return negatives;
        }

        private static string RandomToken(Random random, int length)
        {
            const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
            var builder = new StringBuilder(length);
            for (var index = 0; index < length; index++)
                builder.Append(alphabet[random.Next(alphabet.Length)]);
            return builder.ToString();
        }

        private static string ComputeDataHash(IReadOnlyList<string> names)
        {
            var data = Encoding.UTF8.GetBytes(string.Join("\n", names));
            return Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        }

        private static IEnumerable<string> GetModelPaths()
        {
            yield return Path.Combine(AppContext.BaseDirectory, "mlp_directory_model.json");

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
                yield return Path.Combine(localAppData, "AppDataRebuilder", "mlp_directory_model.json");
        }

        private static DirectoryMlpModel? TryLoad(string path, string dataHash)
        {
            try
            {
                if (!File.Exists(path))
                    return null;

                var model = JsonSerializer.Deserialize<DirectoryMlpModel>(
                    File.ReadAllText(path, Encoding.UTF8),
                    JsonOptions);

                if (model is null
                    || model.Version != ModelVersion
                    || model.FeatureCount != InputCount
                    || model.HiddenSize != HiddenCount
                    || !string.Equals(model.DataHash, dataHash, StringComparison.OrdinalIgnoreCase)
                    || model.HiddenWeights is null
                    || model.HiddenBias is null
                    || model.OutputWeights is null
                    || model.HiddenWeights.Length != HiddenCount
                    || model.HiddenWeights.Any(row => row is null || row.Length != InputCount)
                    || model.HiddenBias.Length != HiddenCount
                    || model.OutputWeights.Length != HiddenCount)
                {
                    return null;
                }

                return model;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                or NotSupportedException or ArgumentException)
            {
                return null;
            }
        }

        private void Save()
        {
            var json = JsonSerializer.Serialize(this, JsonOptions);

            foreach (var path in GetModelPaths())
            {
                try
                {
                    var directory = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(directory))
                        Directory.CreateDirectory(directory);

                    File.WriteAllText(path, json, new UTF8Encoding(false));
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    // 程序目录不可写时尝试 LocalAppData。
                }
            }
        }

        private sealed class TrainingExample
        {
            public TrainingExample(float[] features, float label)
            {
                Features = features;
                Label = label;
            }

            public float[] Features { get; }
            public float Label { get; }
        }
    }

    /// <summary>
    /// 目录内容的轻量规则评分，仅用于校正名称模型的置信度。
    /// </summary>
    internal static class DirectoryMetadataScorer
    {
        private static readonly string[] SystemNames =
        {
            "microsoft", "windows", "packages", "adobe", "google", "mozilla",
            "nvidia", "intel", "amd", "realtek", "steam", "discord", "slack",
            "code", "temp", "cache", "crashdumps", "d3dscache",
            "connecteddevicesplatform", "microsoftedge", "office", "onedrive",
            "spotify", "zoom", "teams", "programs", "locallow", "roaming",
        };

        private static readonly string[] GameNameMarkers =
        {
            "unity", "unreal", "ue4", "ue5", "game", "games", "save", "saved",
            "player", "steam", "launcher", "runtime",
        };

        private static readonly string[] GameFileMarkers =
        {
            "player.log", "output_log.txt", "player-prev.log", "game.log",
            "steam_autocloud.vdf", "savegame", "savegames", "settings.ini",
        };

        private static readonly string[] GameExtensions =
        {
            ".sav", ".dat", ".log", ".json", ".xml", ".db", ".ini", ".cfg",
            ".pak", ".assets", ".bundle",
        };

        public static double Score(string? directoryPath, string folderName)
        {
            var score = 0.5;
            var normalized = DirectoryMlpModel.NormalizeName(folderName);
            if (normalized.Length == 0)
                return 0.5;

            if (SystemNames.Any(system => normalized == system
                || normalized.StartsWith(system + " ", StringComparison.Ordinal)))
            {
                score -= 0.18;
            }

            foreach (var marker in GameNameMarkers)
            {
                if (normalized.Contains(marker, StringComparison.Ordinal))
                {
                    score += 0.04;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
                return Math.Clamp(score, 0.15, 0.95);

            try
            {
                var directories = Directory.EnumerateDirectories(directoryPath)
                    .Take(25)
                    .Select(Path.GetFileName)
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Select(name => name!.ToLowerInvariant())
                    .ToList();

                var files = Directory.EnumerateFiles(directoryPath)
                    .Take(80)
                    .Select(Path.GetFileName)
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Select(name => name!.ToLowerInvariant())
                    .ToList();

                if (directories.Count == 0 && files.Count == 0)
                    score -= 0.10;

                if (directories.Any(name => name is "saved" or "savegames" or "settings"
                    or "userdata" or "remote" or "logs"))
                {
                    score += 0.06;
                }

                if (files.Any(name => GameFileMarkers.Contains(name, StringComparer.OrdinalIgnoreCase)))
                    score += 0.12;

                var gameExtensionCount = files.Count(file =>
                    GameExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase));
                score += Math.Min(0.15, gameExtensionCount * 0.02);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or NotSupportedException or System.Security.SecurityException)
            {
                // 无权限或目录消失时保留名称评分。
            }

            return Math.Clamp(score, 0.15, 0.95);
        }
    }
}
