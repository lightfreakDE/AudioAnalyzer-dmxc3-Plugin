using AudioAnalyzer.AAEventArgs;
using Lumos.GUI.Input.v2;
using Lumos.GUI.Plugin;
using LumosLIB.Tools;
using LumosProtobuf.Input;
using org.dmxc.lumos.Kernel.Input.v2.PluginNodes;
using System;
using System.Linq;
using System.Threading;

namespace AudioAnalyzer
{
    /// <summary>
    /// The node types of the audio analyzer: the analyzer itself with the beat and the volumes, and the spectrum bands.
    /// In mono mode a band sends its value at "Value", in stereo mode at "Value L" and "Value R".
    /// </summary>
    internal sealed class AudioAnalyzerNodeTypes : IDisposable
    {
        public const string ANALYZER_TYPE_ID = "Analyzer";
        public const string ANALYZER_ELEMENT_ID = "Analyzer";
        public const string BEAT_PORT_ID = "Beat";
        public const string VOLUME_LEFT_PORT_ID = "VolumeL";
        public const string VOLUME_RIGHT_PORT_ID = "VolumeR";

        public const string BAND_TYPE_ID = "Band";
        public const string VALUE_PORT_ID = "Value";
        public const string VALUE_LEFT_PORT_ID = "ValueL";
        public const string VALUE_RIGHT_PORT_ID = "ValueR";

        /// <summary>
        /// The most bands, which can be selected in the analyzer
        /// </summary>
        public const int MAX_BANDS = 96;

        private const string CATEGORY = "Audio Analyzer";

        private const string LEGACY_BEAT_ID = "{AB3DAFB8-EF18-42d4-935E-DC2088023438}";
        private const string LEGACY_VOLUME_LEFT_ID = "{384DDEDC-378E-4306-9999-E05632FFF91F}";
        private const string LEGACY_VOLUME_RIGHT_ID = "{9B3C13BC-9FBF-4b93-A18D-4BEA86616EA8}";

        /// <summary>
        /// The sources of the bands in older projects, followed by "-" and the number of the band. They carried the mix in mono mode and the left channel in stereo mode.
        /// </summary>
        private const string LEGACY_SPECTRUM_ID = "{6B78ABC0-D9E4-4c02-997E-023417092587}";

        /// <summary>
        /// The sources of the right channel of the bands in older projects, which existed in stereo mode only
        /// </summary>
        private const string LEGACY_SPECTRUM_RIGHT_ID = "{B0FFCB22-B7F1-45E7-B0C9-46C6E8C79DC1}";

        private readonly GuiPluginBase _plugin;
        private readonly audioAnalysForm _form;
        private readonly object _sync = new object();

        // Read without lock by the values, which come from the threads of the analyzer
        private volatile IPluginNodeType _analyzerType;
        private volatile IPluginNodeType _bandType;

        /// <summary>
        /// The stereo mode of the loaded project, which decides how the bands of older projects are converted; null without a loaded project
        /// </summary>
        private bool? _projectStereo;
        private volatile int _bandCount;
        private long _beatCount;
        private bool _isDisposed;

        public AudioAnalyzerNodeTypes(GuiPluginBase plugin, audioAnalysForm form)
        {
            _plugin = plugin ?? throw new ArgumentNullException(nameof(plugin));
            _form = form ?? throw new ArgumentNullException(nameof(form));

            _form.SendBeat += Form_SendBeat;
            _form.SendLevel += Form_SendLevel;
            _form.SendSpectrum += Form_SendSpectrum;
            _form.SendSpectrumCount += Form_SendSpectrumCount;
        }

        public static string GetBandElementID(int number) => "Band-" + number;

        /// <summary>
        /// Registers the node types, e.g. when the plugin is started
        /// </summary>
        public void Register()
        {
            lock (_sync)
            {
                if (_isDisposed || (_analyzerType != null))
                    return;

                var inputManager = InputManager.getInstance();
                _analyzerType = inputManager.RegisterPluginNodeType(CreateAnalyzerBuilder());
                _analyzerType.SetElements(new[] { new PluginNodeElement(ANALYZER_ELEMENT_ID, CATEGORY) });

                _bandType = inputManager.RegisterPluginNodeType(CreateBandBuilder());
                UpdateBands(_form.usedbands, _form.stereoSpectrum);
            }
        }

        /// <summary>
        /// Unregisters the node types, e.g. when the plugin is stopped
        /// </summary>
        public void Unregister()
        {
            lock (_sync)
            {
                _analyzerType?.Dispose();
                _analyzerType = null;
                _bandType?.Dispose();
                _bandType = null;
            }
        }

        /// <summary>
        /// The bands of older projects can only be converted, when the stereo mode of the project is known
        /// </summary>
        /// <param name="stereo">The stereo mode of the loaded project; null, when the project is closed</param>
        public void SetProjectStereo(bool? stereo)
        {
            lock (_sync)
            {
                if (_projectStereo == stereo)
                    return;

                _projectStereo = stereo;
                _bandType?.UpdateDescription(CreateBandBuilder());
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_isDisposed)
                    return;

                _isDisposed = true;
            }

            _form.SendBeat -= Form_SendBeat;
            _form.SendLevel -= Form_SendLevel;
            _form.SendSpectrum -= Form_SendSpectrum;
            _form.SendSpectrumCount -= Form_SendSpectrumCount;
            Unregister();
        }

        private PluginNodeTypeBuilder CreateAnalyzerBuilder()
        {
            return PluginNodeTypeBuilder.Create(_plugin, ANALYZER_TYPE_ID, CATEGORY)
                .WithCategory(CATEGORY)
                .WithDescription("The beat and the volume of the left and the right channel")
                .AddOutput(BEAT_PORT_ID, "Beat", EWellKnownInputType.Beat)
                .AddOutput(VOLUME_LEFT_PORT_ID, "Volume L", EWellKnownInputType.Numeric, 0.0, 1.0)
                .AddOutput(VOLUME_RIGHT_PORT_ID, "Volume R", EWellKnownInputType.Numeric, 0.0, 1.0)
                .AddLegacyMapping(LEGACY_BEAT_ID, false, ANALYZER_ELEMENT_ID, BEAT_PORT_ID)
                .AddLegacyMapping(LEGACY_VOLUME_LEFT_ID, false, ANALYZER_ELEMENT_ID, VOLUME_LEFT_PORT_ID)
                .AddLegacyMapping(LEGACY_VOLUME_RIGHT_ID, false, ANALYZER_ELEMENT_ID, VOLUME_RIGHT_PORT_ID);
        }

        /// <summary>
        /// The sources of the right channel are always mapped, the other sources only with a known stereo mode of the project
        /// </summary>
        private PluginNodeTypeBuilder CreateBandBuilder()
        {
            var builder = PluginNodeTypeBuilder.Create(_plugin, BAND_TYPE_ID, "Spectrum Band")
                .WithCategory(CATEGORY)
                .WithDescription("The level of a frequency band: in mono mode at Value, in stereo mode at Value L and Value R")
                .AddOutput(VALUE_PORT_ID, "Value", EWellKnownInputType.Numeric, 0.0, 1.0)
                .AddOutput(VALUE_LEFT_PORT_ID, "Value L", EWellKnownInputType.Numeric, 0.0, 1.0)
                .AddOutput(VALUE_RIGHT_PORT_ID, "Value R", EWellKnownInputType.Numeric, 0.0, 1.0);

            var spectrumPortID = (_projectStereo == true) ? VALUE_LEFT_PORT_ID : VALUE_PORT_ID;
            for (var number = 1; number <= MAX_BANDS; number++)
            {
                builder.AddLegacyMapping(LEGACY_SPECTRUM_RIGHT_ID + "-" + number, false, GetBandElementID(number), VALUE_RIGHT_PORT_ID);
                if (_projectStereo.HasValue)
                    builder.AddLegacyMapping(LEGACY_SPECTRUM_ID + "-" + number, false, GetBandElementID(number), spectrumPortID);
            }

            return builder;
        }

        /// <summary>
        /// Offers the bands as elements and clears the outputs, which the current mode does not use
        /// </summary>
        private void UpdateBands(int count, bool stereo)
        {
            lock (_sync)
            {
                _bandCount = count;
                var bandType = _bandType;
                if (bandType is null)
                    return;

                bandType.SetElements(Enumerable.Range(1, count).Select(number => new PluginNodeElement(GetBandElementID(number), GetBandName(number))));
                for (var number = 1; number <= count; number++)
                {
                    var elementID = GetBandElementID(number);
                    if (stereo)
                    {
                        bandType.SetOutputValue(elementID, VALUE_PORT_ID, null);
                    }
                    else
                    {
                        bandType.SetOutputValue(elementID, VALUE_LEFT_PORT_ID, null);
                        bandType.SetOutputValue(elementID, VALUE_RIGHT_PORT_ID, null);
                    }
                }
            }
        }

        /// <summary>
        /// e.g. "Band 3 (80-113 Hz)"; the range depends on the number of bands
        /// </summary>
        private string GetBandName(int number)
        {
            var range = _form.getBandRangeLabel(number);
            return string.IsNullOrEmpty(range) ? "Band " + number : $"Band {number} ({range})";
        }

        private static string GetValuePortID(ESpectrumChannel channel)
        {
            switch (channel)
            {
                case ESpectrumChannel.Left: return VALUE_LEFT_PORT_ID;
                case ESpectrumChannel.Right: return VALUE_RIGHT_PORT_ID;
                default: return VALUE_PORT_ID;
            }
        }

        private void Form_SendBeat(object sender, BeatEventArgs args)
        {
            var beat = (ulong)Interlocked.Increment(ref _beatCount);
            _analyzerType?.SetOutputValue(ANALYZER_ELEMENT_ID, BEAT_PORT_ID, beat);
        }

        private void Form_SendLevel(object sender, LevelEventArgs args)
        {
            var analyzerType = _analyzerType;
            if (analyzerType is null)
                return;

            analyzerType.SetOutputValue(ANALYZER_ELEMENT_ID, VOLUME_LEFT_PORT_ID, ((double)args.VolumeL).Limit(0, 1));
            analyzerType.SetOutputValue(ANALYZER_ELEMENT_ID, VOLUME_RIGHT_PORT_ID, ((double)args.VolumeR).Limit(0, 1));
        }

        private void Form_SendSpectrum(object sender, SpectrumEventArgs args)
        {
            var bandType = _bandType;
            if (bandType is null)
                return;

            var portID = GetValuePortID(args.Channel);
            var count = Math.Min(args.SubLevel.Length, _bandCount);
            for (var index = 0; index < count; index++)
                bandType.SetOutputValue(GetBandElementID(index + 1), portID, args.SubLevel[index].Limit(0, 1));
        }

        private void Form_SendSpectrumCount(object sender, SpectrumCountEventArgs args) => UpdateBands(args.Count, args.Stereo);
    }
}
