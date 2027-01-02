using System;
using System.Collections.Generic;
using System.IO;
using VmsJournal;
using Xunit;

namespace VmsMap.Tests;

public class MapSliceContractTests
{
  private const string InputObjectId = "10000000-0000-0000-0000-000000000001";
  private const string TriggerOn = "closed";

  [Fact]
  public void ADocumentWithPartsAndInputRulesRoundTripsAndValidates()
  {
    var document = new MapSliceDocument
    {
      ServerId = "node-a",
      Parts =
      [
        new MapSliceDevicePart
        {
          ObjectId = InputObjectId,
          SourceKind = "camera",
          SourceId = "camera-1",
          PartKind = "digital_input",
          PartToken = "input1",
        },
      ],
      Arming = new MapSliceArmingPlan
      {
        Subjects =
        [
          new MapSliceArmingSubject
          {
            ObjectId = InputObjectId,
            SourceKind = "camera",
            SourceId = "camera-1",
            PartKind = "digital_input",
            PartToken = "input1",
            AlarmEnabled = true,
            TriggerOn = TriggerOn,
          },
        ],
      },
    };

    MapSliceCodec.Validate(document);
    var roundTrip = MapSliceCodec.Deserialize(MapSliceCodec.Serialize(document));
    Assert.Equal(document.Parts, roundTrip.Parts);
    var subject = Assert.Single(roundTrip.Arming.Subjects);
    Assert.True(subject.AlarmEnabled);
    Assert.Equal(TriggerOn, subject.TriggerOn);
  }

  [Fact]
  public void AnUnknownTriggerPolarityIsRejected()
  {
    var document = new MapSliceDocument
    {
      ServerId = "node-a",
      Arming = new MapSliceArmingPlan
      {
        Subjects =
        [
          new MapSliceArmingSubject
          {
            ObjectId = InputObjectId,
            SourceKind = "camera",
            SourceId = "camera-1",
            PartKind = "digital_input",
            PartToken = "input1",
            TriggerOn = "half-open",
          },
        ],
      },
    };

    Assert.Throws<InvalidDataException>(() => MapSliceCodec.Validate(document));
  }
}
