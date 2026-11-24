using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.EventFiles;
using AutoTrainer.Api.Recording;
using Xunit;

namespace AutoTrainer.Api.Tests.EventFiles;

public class PythonLiteralTests
{
    private static string Json(string repr) => PythonLiteral.ToJson(repr)?.GetRawText() ?? "None";

    private static T Payload<T>(ApiEventKind kind, string repr)
    {
        var payload = EventPayloads.Deserialize(kind, PythonLiteral.ToJson(repr), out var failure);
        Assert.Null(failure);
        return Assert.IsType<T>(payload);
    }

    [Theory]
    [InlineData("None", "None")]
    [InlineData("{'a': None, 'b': True, 'c': False}", "{\"a\":null,\"b\":true,\"c\":false}")]
    [InlineData("{'n': 123456789012345678901234567890}", "{\"n\":123456789012345678901234567890}")]
    [InlineData("[1.5, -0.0, 1e-05, 1.5e+16]", "[1.5,-0.0,1e-05,1.5e+16]")]
    [InlineData("[nan, inf, -inf]", "[null,null,null]")]
    [InlineData("[1, 2,]", "[1,2]")]
    [InlineData("(6.61, -12.3, -0.41)", "[6.61,-12.3,-0.41]")]
    [InlineData("(1,)", "[1]")]
    [InlineData("{'snake_key': 1, 1: 'a', 2.5: 'b', True: 'c', None: 'd'}", "{\"snakeKey\":1,\"1\":\"a\",\"2.5\":\"b\",\"true\":\"c\",\"null\":\"d\"}")]
    [InlineData("{<ApiAlarmKind.animalMissing: 201>: 1}", "{\"201\":1}")]
    [InlineData("<ApiAlarmKind.animalMissing: 201>", "201")]
    [InlineData("<CaptureAnalysisResult.CAPTURE_ONLY: 'capture_only'>", "\"capture_only\"")]
    [InlineData("UUID('5dea4ac2-883b-48c7-98fc-17179250f7dc')", "\"5dea4ac2-883b-48c7-98fc-17179250f7dc\"")]
    [InlineData("a.b.Point(x_pos=1, y_pos=[UUID('u')])", "{\"xPos\":1,\"yPos\":[\"u\"]}")]
    public void ConvertsEachGrammarRow(string repr, string json)
    {
        Assert.Equal(json, Json(repr));
    }

    [Fact]
    public void StringEscapes_AreDecoded()
    {
        var json = PythonLiteral.ToJson("['a\\'b', \"c\\\"d\", 'e\\\\f', '\\n\\t', '\\x41\\u00e9\\U0001F600']")!.Value;

        Assert.Equal(["a'b", "c\"d", "e\\f", "\n\t", "Aé😀"], json.EnumerateArray().Select(e => e.GetString()));
    }

    [Theory]
    [InlineData("datetime.datetime(2026, 1, 1)")]
    [InlineData("b'bytes'")]
    [InlineData("{'a': 1} trailing")]
    [InlineData("'unterminated")]
    [InlineData("'\\q'")]
    [InlineData("{'a' 1}")]
    [InlineData("something")]
    public void RejectsWhatIsNotAProducerRepr(string repr)
    {
        Assert.Throws<PythonLiteralException>(() => PythonLiteral.ToJson(repr));
    }

    [Theory]
    [InlineData("dcs_send_x", "dcsSendX")]
    [InlineData("is_home_on_excessive_drift_enabled", "isHomeOnExcessiveDriftEnabled")]
    [InlineData("rh_max_vp_list", "rhMaxVpList")]
    [InlineData("x", "x")]
    [InlineData("_private", "_private")]
    [InlineData("X", "X")]
    [InlineData("ID_X", "ID_X")]
    [InlineData("123", "123")]
    public void Camelize_MirrorsHumps(string key, string expected)
    {
        Assert.Equal(expected, PythonLiteral.Camelize(key));
    }

    [Fact]
    public void SampleReprs_DeserializeToTheirPayloads()
    {
        Assert.Equal("f1270cc0-baf8-4ee9-9047-1a33bbf38fa5", Payload<ApiSessionStartedPayload>(ApiEventKind.SessionStarted,
            "{'session_id': 'f1270cc0-baf8-4ee9-9047-1a33bbf38fa5', 'is_analysis_deferred': True}").SessionId);

        Assert.Equal("load_cell_engaged_when_in_cage", Payload<ApiTrialStartedPayload>(ApiEventKind.TrialStarted,
            "{'session_id': 'c67071e4-7d0d-40e9-a01f-09611c705ddc', 'trial_id': 4, 'reason': 'load_cell_engaged_when_in_cage'}").Reason);

        Assert.Equal("capture_only", Payload<ApiTrialEndedPayload>(ApiEventKind.TrialEnded,
            "{'session_id': 'f1270cc0-baf8-4ee9-9047-1a33bbf38fa5', 'trial_id': 1, 'result': <CaptureAnalysisResult.CAPTURE_ONLY: 'capture_only'>}").Result);

        var shift = Payload<ApiPelletShiftPayload>(ApiEventKind.IntertrialPelletShift,
            "{'session_id': '2670fdde-d8b5-44c3-841d-bda9e082a8ef', 'trial_id': 38, 'batch_id': '3a08bc76-6418-4814-bf9f-24c22f56d179', 'source': <ApiPelletShiftSource.TONGUE_EATEN: 2>, 'shift': {'x': 0, 'y': 0.5, 'z': 0}, 'deferred': False}");
        Assert.Equal(38, shift.TrialId);

        var response = Payload<ApiIntertrialResponsePayload>(ApiEventKind.IntertrialResponse,
            "{'session_id': 'da8f5d0f-1f36-4d83-bea7-8455d418d01c', 'trial_id': 69, 'batch_id': 'd8390463-d2b7-4c8d-a4f2-5ee09fc46386', 'response_data': IntertrialResponse(rh_max_vp_list=[(6.6153940369911926, -12.325460047366025, -0.41528258097935034)], reach_events=[ReachEvent(init=785, end=883, max=878, method='tongue', outcome='dropped', delay_since_presented=5.233333333333333)], other_events=[ReachEvent(init=0, end=787, max=-1, method='tongue', outcome='dropped', delay_since_presented=0.0)], hand_events=[], food_consumed=0, successful_reaches=0, pellets_presented=1, total_reaches=1)}");
        Assert.Equal(6.6153940369911926, response.ResponseData!.RhMaxVpList[0]![0]);
        Assert.Equal((785, 5.233333333333333), (response.ResponseData.ReachEvents[0].Init,
            response.ResponseData.ReachEvents[0].DelaySincePresented));

        Assert.Equal(ApiAlarmKind.AnimalMissing, Payload<ApiAlarmStatus>(ApiEventKind.AlarmChanged,
            "{'alarm_id': <ApiAlarmKind.animalMissing: 201>, 'is_active': True, 'is_enabled': True, 'is_auto_resume_enabled': True, 'is_stop_condition': False}").AlarmId);

        var animal = Payload<ApiAnimalStatus>(ApiEventKind.AnimalSelected,
            "{'identifier': '62c8d0c7-48bf-4b65-baa2-51709a141fad', 'name': 'Lingo002', 'dcs_send_x': 2.499999999999999, 'dcs_send_y': 11.500000000000002, 'dcs_send_z': -8.0, 'target_y_limit': 11.500000000000002, 'reach_status_total': {'pellets_presented': 1684, 'pellets_consumed': 54, 'reaches': 196, 'successful_reaches': 28}, 'reach_status_day': {'pellets_presented': 110, 'pellets_consumed': 4, 'reaches': 2, 'successful_reaches': 0}}");
        Assert.Equal((2.499999999999999, 1684), (animal.DcsSendX, animal.ReachStatusTotal.PelletsPresented));

        var status = Payload<ApiSystemStatus>(ApiEventKind.SystemStatus, SystemStatusRepr);
        Assert.Equal(("ba839ef8-92b3-4111-8771-429e78378454", ApiApplicationMode.InTraining),
            (status.Project.SessionId, status.ApplicationMode));
        Assert.Equal(8, status.Alarms.Count);

        Assert.Equal(1794380400.0, Payload<ApiDayStartedPayload>(ApiEventKind.DayStarted,
            "{'date': 1794380400.0, 'day_path': '/home/autotrainer/Documents/RawDataLocal/20261111/agx003'}").Date);

        Assert.Equal(3, Payload<ApiCountChangePayload>(ApiEventKind.DayReachCountChanged, "{'change': 1, 'count': 3}").Count);

        Assert.Equal(7000, Payload<ApiReleaseTonePayload>(ApiEventKind.AutoClampPlayReleaseTone,
            "{'frequency': 7000, 'duration': 0.5}").Frequency);

        Assert.NotNull(EventPayloads.Deserialize(ApiEventKind.DeviceCommandSend,
            PythonLiteral.ToJson("{'context': UUID('5dea4ac2-883b-48c7-98fc-17179250f7dc')}"), out var failure));
        Assert.Null(failure);

        Assert.Null(PythonLiteral.ToJson("None"));
    }

    private const string SystemStatusRepr =
        "{'application_mode': <ApiApplicationMode.IN_TRAINING: 300>, 'training_mode': <ApiTrainingMode.MANUAL: 100>, 'animal': {'identifier': '62c8d0c7-48bf-4b65-baa2-51709a141fad', 'name': 'Lingo002', 'dcs_send_x': 2.499999999999999, 'dcs_send_y': 11.500000000000002, 'dcs_send_z': -8.0, 'target_y_limit': 11.500000000000002, 'reach_status_total': {'pellets_presented': 1574, 'pellets_consumed': 50, 'reaches': 194, 'successful_reaches': 28}, 'reach_status_day': {'pellets_presented': 41, 'pellets_consumed': 0, 'reaches': 0, 'successful_reaches': 0}}, 'project': {'day_path': '/home/autotrainer/Documents/RawDataLocal/20261110/agx003', 'trial_id': 94, 'session_id': 'ba839ef8-92b3-4111-8771-429e78378454'}, 'alarms': [{'alarm_id': <ApiAlarmKind.thrashing: 301>, 'is_active': False, 'is_enabled': False, 'is_auto_resume_enabled': False, 'is_stop_condition': True}, {'alarm_id': <ApiAlarmKind.animalEvasion: 701>, 'is_active': False, 'is_enabled': True, 'is_auto_resume_enabled': True, 'is_stop_condition': False}, {'alarm_id': <ApiAlarmKind.systemMaintenance: 601>, 'is_active': False, 'is_enabled': True, 'is_auto_resume_enabled': True, 'is_stop_condition': False}, {'alarm_id': <ApiAlarmKind.systemFault: 501>, 'is_active': False, 'is_enabled': True, 'is_auto_resume_enabled': True, 'is_stop_condition': False}, {'alarm_id': <ApiAlarmKind.externalDoors: 101>, 'is_active': False, 'is_enabled': True, 'is_auto_resume_enabled': True, 'is_stop_condition': False}, {'alarm_id': <ApiAlarmKind.animalImmobile: 210>, 'is_active': False, 'is_enabled': True, 'is_auto_resume_enabled': True, 'is_stop_condition': False}, {'alarm_id': <ApiAlarmKind.animalMissing: 201>, 'is_active': False, 'is_enabled': True, 'is_auto_resume_enabled': True, 'is_stop_condition': False}, {'alarm_id': <ApiAlarmKind.deviceCommunication: 401>, 'is_active': False, 'is_enabled': True, 'is_auto_resume_enabled': True, 'is_stop_condition': True}], 'detectors': [{'detector_id': <ApiDetectorKind.frontDoor: 101>, 'is_active': False, 'is_enabled': True}, {'detector_id': <ApiDetectorKind.slidingDoor: 102>, 'is_active': False, 'is_enabled': True}, {'detector_id': <ApiDetectorKind.loadCellThrash: 201>, 'is_active': False, 'is_enabled': True}, {'detector_id': <ApiDetectorKind.audioThrash: 202>, 'is_active': False, 'is_enabled': True}, {'detector_id': <ApiDetectorKind.pelletMisplaced: 301>, 'is_active': False, 'is_enabled': True}, {'detector_id': <ApiDetectorKind.deviceAckTimeOut: 401>, 'is_active': False, 'is_enabled': True}], 'pellet_device': {'dcs_send_x': 2.499999999999999, 'dcs_send_y': 11.500000000000002, 'dcs_send_z': -8.0, 'dcs_x': 2.5037537143619337, 'dcs_y': 11.502487089067037, 'dcs_z': -8.004180444617294, 'load_arm': 85.0, 'barrier_arm': 104.99, 'is_barrier_arm_active': False, 'is_home_on_excessive_drift_enabled': False, 'is_tunnel_sweep_enabled': False}, 'tunnel_device': {'magnet_intensity': 64.46, 'is_gate_open': True, 'is_fan_on': False}, 'behavior': {'baseline_magnet_intensity': 64.46, 'reaches': {'pellets_presented': 1574, 'pellets_consumed': 50, 'reaches': 194, 'successful_reaches': 28}, 'is_live_analysis_enabled': True, 'is_pellet_delivery_enabled': True, 'is_pellet_cover_enabled': False, 'is_intertrial_pellet_shift_enabled': False, 'is_triangle_pellet_distance_detection_enabled': False, 'is_auto_close_gate_on_intertrial_enabled': True, 'is_auto_clamp_enabled': True, 'is_batch_trials_enabled': True}}";
}
