FROM ubuntu:22.04
USER root
COPY install-build-dependencies.sh /build/install-build-dependencies.sh
RUN bash /build/install-build-dependencies.sh
USER pitcrew
WORKDIR /work
CMD ["sleep", "infinity"]
