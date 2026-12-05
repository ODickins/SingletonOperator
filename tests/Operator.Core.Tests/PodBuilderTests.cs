using FluentAssertions;
using k8s.Models;
using SingletonOperator.Core.Reconciliation;
using static SingletonOperator.Core.Tests.Fixtures;

namespace SingletonOperator.Core.Tests;

public sealed class PodBuilderTests
{
    [Fact]
    public void Pod_name_is_exactly_the_singleton_name_and_never_generated()
    {
        var pod = PodBuilder.Build(Singleton(s => s.Spec.Template.Metadata.Name = "ignored"));

        pod.Metadata.Name.Should().Be(Name);
        pod.Metadata.GenerateName.Should().BeNull();
        pod.Metadata.NamespaceProperty.Should().Be(Ns);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Never")]
    [InlineData("OnFailure")]
    public void RestartPolicy_is_forced_to_Always(string? policy)
    {
        var pod = PodBuilder.Build(Singleton(s => s.Spec.Template.Spec.RestartPolicy = policy));

        pod.Spec.RestartPolicy.Should().Be("Always");
    }

    [Fact]
    public void Pod_has_singleton_label_template_labels_and_controller_reference()
    {
        var pod = PodBuilder.Build(Singleton());

        pod.Metadata.Labels.Should().Contain(SingletonConstants.SingletonLabel, Name).And.Contain("app", "kuma");
        var owner = pod.Metadata.OwnerReferences.Should().ContainSingle().Subject;
        owner.Controller.Should().BeTrue();
        owner.BlockOwnerDeletion.Should().BeTrue();
        owner.Uid.Should().Be(Uid);
    }

    [Fact]
    public void Template_cannot_override_the_singleton_label()
    {
        var pod = PodBuilder.Build(Singleton(s => s.Spec.Template.Metadata.Labels[SingletonConstants.SingletonLabel] = "other"));

        pod.Metadata.Labels[SingletonConstants.SingletonLabel].Should().Be(Name);
    }

    [Fact]
    public void Storage_volume_and_mount_are_injected_into_every_container()
    {
        var s = WithStorage();
        s.Spec.Template.Spec.Containers.Add(new V1Container { Name = "sidecar", Image = "busybox" });

        var pod = PodBuilder.Build(s);

        var volume = pod.Spec.Volumes.Should().ContainSingle(v => v.Name == "data").Subject;
        volume.PersistentVolumeClaim.ClaimName.Should().Be("kuma-data");
        pod.Spec.Containers.Should().AllSatisfy(c =>
            c.VolumeMounts.Should().ContainSingle(m => m.Name == "data" && m.MountPath == "/app/data"));
    }

    [Fact]
    public void Storage_mount_is_injected_into_init_containers()
    {
        var s = WithStorage();
        s.Spec.Template.Spec.InitContainers = [new V1Container { Name = "init", Image = "busybox" }];

        var pod = PodBuilder.Build(s);

        pod.Spec.InitContainers.Should().ContainSingle().Which.VolumeMounts
            .Should().ContainSingle(m => m.Name == "data" && m.MountPath == "/app/data");
    }

    [Fact]
    public void Injected_volume_replaces_a_template_volume_with_the_same_name()
    {
        var s = WithStorage();
        s.Spec.Template.Spec.Volumes = [new V1Volume { Name = "data", EmptyDir = new V1EmptyDirVolumeSource() }];
        s.Spec.Template.Spec.Containers[0].VolumeMounts = [new V1VolumeMount { Name = "data", MountPath = "/old" }];

        var pod = PodBuilder.Build(s);

        pod.Spec.Volumes.Should().ContainSingle().Which.PersistentVolumeClaim.Should().NotBeNull();
        pod.Spec.Containers[0].VolumeMounts.Should().ContainSingle().Which.MountPath.Should().Be("/app/data");
    }

    [Fact]
    public void Build_does_not_mutate_the_singleton()
    {
        var s = WithStorage();

        _ = PodBuilder.Build(s);

        s.Spec.Template.Spec.Volumes.Should().BeNull();
        s.Spec.Template.Spec.RestartPolicy.Should().BeNull();
        s.Spec.Template.Spec.Containers[0].VolumeMounts.Should().BeNull();
    }

    [Fact]
    public void Hash_is_stored_in_annotation_and_stable()
    {
        var a = PodBuilder.Build(Singleton());
        var b = PodBuilder.Build(Singleton());

        a.Metadata.Annotations[SingletonConstants.TemplateHashAnnotation].Should()
            .Be(b.Metadata.Annotations[SingletonConstants.TemplateHashAnnotation])
            .And.Be(PodBuilder.TemplateHash(Singleton()))
            .And.MatchRegex("^[0-9a-f]{20}$");
    }

    [Fact]
    public void Hash_is_pinned()
    {
        // The hash must not change between operator versions: a change would restart every
        // Singleton pod in the cluster on upgrade. If this fails, the hash input changed.
        // The fixture includes quantities and int-or-string ports so a client-library change to
        // their serialisation is caught here, not by every pod restarting on upgrade.
        var s = WithStorage();
        var c = s.Spec.Template.Spec.Containers[0];
        c.Resources = new V1ResourceRequirements
        {
            Requests = new Dictionary<string, ResourceQuantity> { ["cpu"] = new("100m"), ["memory"] = new("128Mi") },
            Limits = new Dictionary<string, ResourceQuantity> { ["cpu"] = new("1"), ["memory"] = new("1Gi") },
        };
        c.Ports = [new V1ContainerPort { Name = "http", ContainerPort = 3001 }];
        c.ReadinessProbe = new V1Probe { HttpGet = new V1HTTPGetAction { Path = "/", Port = "http" } };
        c.LivenessProbe = new V1Probe { TcpSocket = new V1TCPSocketAction { Port = 3001 } };

        PodBuilder.TemplateHash(s).Should().Be("2bf7dcfdbd2f9ed4fde7");
    }

    [Fact]
    public void Hash_ignores_label_insertion_order()
    {
        var a = Singleton(s => s.Spec.Template.Metadata.Labels = new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" });
        var b = Singleton(s => s.Spec.Template.Metadata.Labels = new Dictionary<string, string> { ["b"] = "2", ["a"] = "1" });

        PodBuilder.TemplateHash(a).Should().Be(PodBuilder.TemplateHash(b));
    }

    [Fact]
    public void Hash_changes_with_template()
    {
        var before = PodBuilder.TemplateHash(Singleton());
        var after = PodBuilder.TemplateHash(Singleton(s => s.Spec.Template.Spec.Containers[0].Image = "other"));

        after.Should().NotBe(before);
    }

    [Fact]
    public void Hash_ignores_status_and_metadata_outside_the_template()
    {
        var before = PodBuilder.TemplateHash(Singleton());
        var after = PodBuilder.TemplateHash(Singleton(s =>
        {
            s.Status = new() { Phase = "Running", RestartCount = 5 };
            s.Metadata.Labels = new Dictionary<string, string> { ["team"] = "x" };
            s.Metadata.Generation = 99;
        }));

        after.Should().Be(before);
    }

    [Fact]
    public void Hash_ignores_storage_retention()
    {
        // retainOnDelete only affects the claim's owner reference, never the pod.
        PodBuilder.TemplateHash(WithStorage(retain: true)).Should().Be(PodBuilder.TemplateHash(WithStorage(retain: false)));
    }

    [Fact]
    public void Hash_ignores_claim_only_storage_settings()
    {
        // Size and class only matter when the claim is created; changing them must not restart the pod.
        var before = PodBuilder.TemplateHash(WithStorage());
        var after = PodBuilder.TemplateHash(Singleton(s => s.Spec.Storage =
        [
            new() { Name = "data", Size = "20Gi", StorageClassName = "fast", MountPath = "/app/data", RetainOnDelete = false },
        ]));

        after.Should().Be(before);
    }

    [Fact]
    public void Hash_changes_with_mount_path_or_volume_name()
    {
        var before = PodBuilder.TemplateHash(WithStorage());

        PodBuilder.TemplateHash(Singleton(s => s.Spec.Storage = [new() { Name = "data", Size = "2Gi", MountPath = "/other" }])).Should().NotBe(before);
        PodBuilder.TemplateHash(Singleton(s => s.Spec.Storage = [new() { Name = "state", Size = "2Gi", MountPath = "/app/data" }])).Should().NotBe(before);
    }

    [Fact]
    public void Template_cannot_spoof_the_hash_annotation()
    {
        var spoofed = Singleton(s => s.Spec.Template.Metadata.Annotations = new Dictionary<string, string>
        {
            [SingletonConstants.TemplateHashAnnotation] = "spoofed",
        });

        PodBuilder.Build(spoofed).Metadata.Annotations[SingletonConstants.TemplateHashAnnotation]
            .Should().NotBe("spoofed").And.Be(PodBuilder.TemplateHash(spoofed));
    }

    [Fact]
    public void Template_without_metadata_or_spec_still_builds()
    {
        var s = Singleton(x => x.Spec.Template = new V1PodTemplateSpec());

        var pod = PodBuilder.Build(s);

        pod.Metadata.Labels.Should().ContainKey(SingletonConstants.SingletonLabel);
        pod.Spec.RestartPolicy.Should().Be("Always");
    }
}
