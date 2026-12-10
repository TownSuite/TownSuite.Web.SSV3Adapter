
library 'ts-jenkins-shared-library@main'

// Jenkins builds every PR twice: pr-head (the branch tip) and pr-merge (the tip merged into main,
// and the check branch protection requires). For Renovate PRs the head build adds nothing, so end
// it before the pipeline starts.
if (env.BRANCH_NAME?.endsWith('-head') && (env.CHANGE_BRANCH ?: '').startsWith('renovate/')) {
  echo "Skipping ${env.BRANCH_NAME}: the pr-merge build covers this Renovate PR."
  return
}

// main and release branches start at most one build an hour instead of one per push: a push
// that arrives inside the hour waits in the queue, later pushes fold into that one build, and
// it builds the newest commit when the hour is up. A build started by hand is not held back
// (userBoost). Pull requests and other branches build on every push; the limit there is set
// too high to ever apply. TownSuite/TownSuite.IssueTracker#17881.
int builds_per_hour = townsuite.is_publishing_branch() ? 1 : 1000

// The build's time limit comes from the shared library, so that it changes in one place for every
// repository. TownSuite/TownSuite.IssueTracker#16449.
int job_timeout = townsuite.job_timeout_minutes()

pipeline {
    agent none
    options {
        rateLimitBuilds(throttle: [count: builds_per_hour, durationName: 'hour', userBoost: true])
        copyArtifactPermission('*/TownSuite-Artifact-Publish')
        buildDiscarder(logRotator(numToKeepStr: '10'))
        timestamps()
        timeout(time: job_timeout, unit: 'MINUTES')
        skipDefaultCheckout true
    }
    environment {
        AUTOCONFIGURE_NUGET = 'true'
        AUTOCONFIGURE_DOCKER = 'true'
    }
    stages {
        stage('Start Automation Script') {
            agent { label 'starting-agent' }
            steps {
                script {
                    townsuite_automation2.start_linux()
                }
            }
        }    
        // The build runs beside the AI code review rather than after it, so the review adds no time
        // to the build and holds no build VM. The build stage is not re-indented under this block.
        stage('Build and Review') {
            parallel {
        stage('Pipeline') {
            agent { label townsuite_automation2.get_linux_label() }
            stages {
                stage('Environment Setup') {
                    steps {
                        script {
                            townsuite.common_environment_configuration()
                            townsuite.checkout_scm()
                        }
                    }
                }
                stage('Build') {
                    steps {
                        sh '''
                        chmod +x buildrelease.ps1
                        ./buildrelease.ps1
                        '''
                    }
                }
                stage('Code Sign') {
                    when {
                        expression { return env.BRANCH_NAME.startsWith('PR-') == false }
                    }
                    steps {
                        echo 'Code Signing happening here....'
                        script {
                            townsuite.codesign "${env.WORKSPACE}", "*TownSuite*.dll;*TownSuite*.exe", false
                        }
                    }
                }
                stage('Nuget Package') {
                    steps {
                        sh '''
                        chmod +x build_nuget.ps1
                        ./build_nuget.ps1
                        '''
                    }
                }
                stage('Archive') {
                    steps {
                        echo 'archiving artifacts'
                        script {
                            townsuite.archiveWithRetryAndLock('build/*.nupkg,build/parameterproperties.txt', 3)
                        }
                    }
                }
            }
        }
                stage('AI Code Review') {
                    when {
                        // Pull request builds only: the review needs a pull request to read and comment on.
                        // Renovate PRs are version bumps; there is nothing for the reviewer to assess.
                        expression { return env.BRANCH_NAME.startsWith('PR-') && !(env.CHANGE_BRANCH ?: '').startsWith('renovate/') }
                    }
                    // On an LXC agent of its own, which townsuite.ai_code_review() starts and stops. No agent
                    // here: the helper places itself. It keeps the review advisory (unstable, never failed).
                    steps {
                        script {
                            townsuite.ai_code_review()
                        }
                    }
                }
            }
        }
    }
    post {
        always {
            CleanupVirtualMachines()
        }
        success {
            echo 'Pipeline executed successfully.'
        }
        failure {
            echo 'Pipeline failed.'
        }
        aborted {
            echo 'Pipeline was aborted.'
        }
    }
}

def CleanupVirtualMachines() {
    node('stopping-agent') {
        cleanWs()
        script {
            townsuite_automation2.stop_automation()
        }
    }
}